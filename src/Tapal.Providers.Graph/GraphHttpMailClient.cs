using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Innvt.Framework.Core.Transport;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Core.Providers;
using Tapal.Providers.Shared;

namespace Tapal.Providers.Graph;

/// <summary>
/// Microsoft Graph adapter. Bearer requests are admitted against the configured
/// API root before send. A caller-injected <see cref="HttpClient"/> and alternate
/// root are caller-trusted: this type cannot disable that handler's redirects,
/// cookies, or request rewrites and does not authenticate the network peer.
/// Tapal's production/design factories provide their own no-redirect, no-cookie
/// transports with the default Graph root.
/// </summary>
public sealed partial class GraphHttpMailClient : IGraphMailClient, IGraphOperationReconciliationClient, IGraphOperationStateClient, IGraphPersonalInformationStateClient, IGraphContactPhotoClient, IGraphContactFolderClient, IGraphTrackedSendClient
{
    private const int MaxGraphJsonResponseBytes = 8 * 1024 * 1024;
    private const int MaxGraphMessageStateResponseBytes = MailSubscriptionCurrentActionsFormat.MaximumRequiredReadVerificationResponseBytes;
    // The legacy expanded-message route can contain base64 attachment bodies.
    // It is separate from ordinary list/metadata JSON and has a larger finite cap.
    private const int MaxGraphExpandedMessageResponseBytes = 128 * 1024 * 1024;
    private readonly HttpClient httpClient;
    private readonly Action<CancellationToken>? hostAccessAdmission;
    private readonly Uri baseUri;
    private readonly GraphTransportCustodyMode custodyMode;

    /// <summary>Creates a Graph adapter with a caller-owned HTTP transport.</summary>
    /// <param name="httpClient">Caller-owned bearer transport. The caller must
    /// control its redirect, cookie, handler and endpoint policy; Tapal does not
    /// dispose it.</param>
    /// <param name="baseUri">Optional caller-trusted Graph API root. Bearer requests require an absolute HTTP(S) directory URI without userinfo, query, or fragment.</param>
    /// <param name="hostAccessAdmission">Optional owner-supplied host policy checked
    /// with the caller's or linked deadline token before any provider send;
    /// omitted for caller-owned provider/test clients.</param>
    /// <param name="custodyMode">Origin custody enforcement mode; App-owned factory transports enforce strict Microsoft Graph origin and redirect custody.</param>
    public GraphHttpMailClient(HttpClient httpClient, Uri? baseUri = null,
        Action<CancellationToken>? hostAccessAdmission = null,
        GraphTransportCustodyMode custodyMode = GraphTransportCustodyMode.CallerInjectedOutsideReleaseGuarantee)
    {
        this.httpClient = httpClient;
        this.hostAccessAdmission = hostAccessAdmission;
        this.baseUri = baseUri ?? new Uri("https://graph.microsoft.com/v1.0/");
        this.custodyMode = custodyMode;
    }

    public static GraphHttpMailClient CreateAppOwned(
        HttpClient httpClient,
        Action<CancellationToken>? hostAccessAdmission = null) =>
        new(
            httpClient,
            new Uri("https://graph.microsoft.com/v1.0/"),
            hostAccessAdmission,
            GraphTransportCustodyMode.AppOwnedFactory);

    public async Task<IReadOnlyList<GraphMailFolder>> ListFoldersAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var folders = new List<GraphMailFolder>();
        var nextPath = "me/mailFolders?$top=100";
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
        do
        {
            pages.Admit(nextPath, "me/mailFolders");
            var response = await SendJsonAsync<GraphCollectionResponse<GraphFolderDto>>(
                Request(HttpMethod.Get, nextPath, accessToken), cancellationToken, pageBudget: pages);
            pages.AcceptItems(response.Value?.Count ?? 0);
            folders.AddRange((response.Value ?? []).Select(folder => new GraphMailFolder(
                Id: folder.Id ?? string.Empty,
                DisplayName: folder.DisplayName ?? "Folder",
                Kind: FolderKind(folder.DisplayName, folder.WellKnownName),
                TotalCount: folder.TotalItemCount,
                UnreadCount: folder.UnreadItemCount,
                ParentFolderId: folder.ParentFolderId)));
            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, "me/mailFolders");
        }
        while (nextPath is not null);

        return folders;
    }

    public async Task<IReadOnlyList<GraphCategory>> ListCategoriesAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var categories = new List<GraphCategory>();
        var nextPath = "me/outlook/masterCategories";
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
        do
        {
            pages.Admit(nextPath, "me/outlook/masterCategories");
            var response = await SendJsonAsync<GraphCollectionResponse<GraphCategoryDto>>(
                Request(HttpMethod.Get, nextPath, accessToken), cancellationToken, pageBudget: pages);
            pages.AcceptItems(response.Value?.Count ?? 0);
            categories.AddRange((response.Value ?? []).Select(category => new GraphCategory(
                Id: category.Id ?? category.DisplayName ?? "category",
                DisplayName: category.DisplayName ?? category.Id ?? "Category",
                Color: category.Color)));
            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, "me/outlook/masterCategories");
        }
        while (nextPath is not null);

        return categories;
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
        var effectiveLimit = Math.Max(1, limit);
        var queryString = BuildMessageQueryString(select, effectiveLimit, query);
        var summaries = new List<GraphMessageSummary>();
        var collectionPath = $"me/mailFolders/{Uri.EscapeDataString(folderId)}/messages";
        var nextPath = $"{collectionPath}?{queryString}";
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
        do
        {
            pages.Admit(nextPath, collectionPath);
            var response = await SendJsonAsync<GraphCollectionResponse<GraphMessageDto>>(
                Request(HttpMethod.Get, nextPath, accessToken), cancellationToken,
                pageBudget: pages, caseInsensitiveAllProperties: true);
            pages.AcceptItems(response.Value?.Count ?? 0);
            summaries.AddRange((response.Value ?? [])
                .Take(effectiveLimit - summaries.Count)
                .Select(ToSummary));
            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, collectionPath, willFollow: summaries.Count < effectiveLimit);
        }
        while (summaries.Count < effectiveLimit && nextPath is not null);

        return summaries;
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
            cancellationToken,
            messageRequired: true,
            maximumResponseBytes: MaxGraphExpandedMessageResponseBytes);
        byte[]? raw = null;
        GraphAttachment[]? attachments = null;
        var transferred = false;
        try
        {
            raw = await ReadRawMimeAsync(messageId, accessToken, cancellationToken);
            var sourceAttachments = message.Attachments ?? [];
            attachments = new GraphAttachment[sourceAttachments.Count];
            for (var index = 0; index < sourceAttachments.Count; index++)
            {
                var attachment = sourceAttachments[index];
                byte[]? decoded = null;
                try
                {
                    decoded = DecodeBase64(attachment.ContentBytes);
                    attachments[index] = new GraphAttachment(
                        attachment.Id ?? attachment.Name ?? "attachment",
                        attachment.Name ?? "attachment",
                        attachment.ContentType ?? "application/octet-stream", decoded);
                    decoded = null;
                }
                finally
                {
                    if (decoded is not null)
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(decoded);
                }
            }

            var result = new GraphMessage(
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
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                if (raw is not null)
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(raw);
                if (attachments is not null)
                    foreach (var attachment in attachments)
                        if (attachment is not null)
                            System.Security.Cryptography.CryptographicOperations.ZeroMemory(attachment.Content);
            }
        }
    }

    public async Task<GraphMessageState> GetMessageStateAsync(
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        var requiredReadLimit = Tapal.Data.Store.OperationReplayCompletionFlight.TakeRequiredSubscriptionReadResponseLimit(
            MailProviderKind.MicrosoftGraph, messageId);
        if (requiredReadLimit is { } selectedLimit && selectedLimit != MaxGraphMessageStateResponseBytes)
            throw new InvalidOperationException("The original Read response bound is unavailable.");
        if (!IsValidIdentity(messageId))
            throw new InvalidDataException("Microsoft Graph message state requires a valid requested message ID.");

        using var request = Request(
            HttpMethod.Get,
            $"me/messages/{Uri.EscapeDataString(messageId)}?$select=id,parentFolderId,isRead,flag,categories",
            accessToken);
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request, GraphSmallBodyDeadline, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new GraphMessageState(
                Exists: false,
                FolderId: null,
                IsRead: false,
                IsFlagged: false,
                CategoryIds: [],
                HasExplicitCategoryArray: false);
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var message = await ReadBoundedGraphJsonAsync(response,
            JsonTypeInfo<GraphMessageDto>(), MaxGraphMessageStateResponseBytes, cancellationToken,
            caseInsensitiveRootProperties: true,admitBeforeModel:requiredReadLimit is null ? null :
                Tapal.Data.Store.OperationReplayCompletionFlight.AdmitRequiredSubscriptionReadJson);
        if (!IsValidIdentity(message.Id) ||
            !string.Equals(message.Id, messageId, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "Microsoft Graph message state did not attest the requested message ID.");
        }

        return new GraphMessageState(
            Exists: true,
            FolderId: message.ParentFolderId,
            IsRead: message.IsRead,
            IsFlagged: string.Equals(message.Flag?.FlagStatus, "flagged", StringComparison.OrdinalIgnoreCase),
            CategoryIds: message.Categories ?? [],
            HasExplicitCategoryArray: message.Categories is not null)
        {
            // A missing scalar retains the old false default; it cannot
            // produce the affirmative true required by the new prerequisite.
            HasPositiveReadObservation = requiredReadLimit is not null && message.IsRead
        };
    }

    public async Task<GraphSendResult> SendAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphDraftRequest request,
        CancellationToken cancellationToken)
    {
        using var sendRequest = Request(
            HttpMethod.Post,
            "me/sendMail",
            accessToken,
            new GraphSendMailRequest(CaptureOutgoingMessage(request, cancellationToken), SaveToSentItems: true));
        using var response = await SendGraphHeadersWithDeadlineAsync(
            sendRequest, GraphSmallBodyDeadline, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Accepted)
            throw new InvalidDataException(
                "Microsoft Graph returned an unexpected Send acknowledgement status.");

        // The original 202 response has no message ID or delivery proof. A
        // future tracked-draft route must retain its own immutable-ID receipt;
        // inventing an ID here cannot stand in for that durable association.
        return new GraphSendResult(Accepted: true, ObservedAt: DateTimeOffset.UtcNow);
    }

    public async Task<bool> ContainsOperationIdentityAsync(
        GraphAccountSettings settings,
        string accessToken,
        string operationIdentity,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        var folder = kind == MessageOperationKind.SaveDraft ? "drafts" : "sentitems";
        var collectionPath = $"me/mailFolders/{folder}/messages";
        var nextPath = $"{collectionPath}?$top=50&$select=id,internetMessageHeaders&$orderby=lastModifiedDateTime desc";
        var pages = new GraphPageBudget(baseUri, 5);
        while (nextPath is not null)
        {
            pages.Admit(nextPath, collectionPath);
            var response = await SendJsonAsync<GraphCollectionResponse<GraphMessageDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken, pageBudget: pages);
            pages.AcceptItems(response.Value?.Count ?? 0);
            if ((response.Value ?? []).Any(message =>
                    (message.InternetMessageHeaders ?? []).Any(header =>
                        string.Equals(header.Name, ProviderOperationIdentity.HeaderName, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(header.Value, operationIdentity, StringComparison.Ordinal))))
            {
                return true;
            }

            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, collectionPath);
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
        GraphCollectionResponse<GraphMessageDto> response;
        try
        {
            response = await SendFallbackJsonAsync<GraphCollectionResponse<GraphMessageDto>>(
                Request(HttpMethod.Get, path, accessToken), cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }
        if (response.Value is null)
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        var candidates = response.Value;
        if (response.ODataNextLink is not null || candidates.Count > candidateLimit)
        {
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }

        var exactMatches = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.Id) || candidate.Id.Length > 4096)
            {
                return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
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
                return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
            }

            if (timestamp < criteria.WindowStart || timestamp > criteria.WindowEnd)
                continue;

            ProviderOperationFallbackCandidateResult match;
            try
            {
                using var raw = await GetFallbackRawMimeAsync(settings, accessToken,
                    candidate.Id, cancellationToken);
                match = ProviderOperationFallbackFingerprint.Evaluate(criteria,
                    raw.RawMime, timestamp, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or ProviderMessageNotFoundException or ArgumentException)
            {
                return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
            }
            if (match == ProviderOperationFallbackCandidateResult.Incomplete)
                return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
            if (match == ProviderOperationFallbackCandidateResult.ExactMatch)
            {
                exactMatches++;
                if (exactMatches > 1)
                {
                    return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
                }
            }
        }

        return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: true);
    }

    private async Task<T> SendFallbackJsonAsync<T>(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using (request)
        using (var response = await SendGraphHeadersWithDeadlineAsync(
                   request, GraphSmallBodyDeadline, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
                throw GraphResponseFailure(response, messageRequired: false);
            return await ProviderFallbackJsonResponseReader.ReadAsync(
                response, JsonTypeInfo<T>(), cancellationToken);
        }
    }

    public async Task<string> CreateDraftAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphDraftRequest request,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GraphMessageDto>(
            Request(HttpMethod.Post, "me/messages", accessToken, CaptureOutgoingMessage(request, cancellationToken)),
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
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);

        do
        {
            pages.Admit(nextPath, "me/calendarView");
            var remaining = limit - events.Count;
            var response = await SendJsonAsync<GraphCollectionResponse<GraphCalendarEventDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken, pageBudget: pages);
            pages.AcceptItems(response.Value?.Count ?? 0);
            events.AddRange((response.Value ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item.Id))
                .Select(ToCalendarEvent)
                .Take(remaining));
            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, "me/calendarView", willFollow: events.Count < limit);
        }
        while (events.Count < limit && nextPath is not null);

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
        var nextPath = options.CalendarDeltaLink is null
            ? $"me/calendarView/delta?startDateTime={Uri.EscapeDataString(ToProviderInstant(options.StartsAfter))}&endDateTime={Uri.EscapeDataString(ToProviderInstant(options.EndsBefore))}"
            : options.CalendarDeltaLink!;
        string? deltaLink = null;
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);

        do
        {
            pages.Admit(nextPath, "me/calendarView/delta");
            var response = await SendJsonAsync<GraphCollectionResponse<GraphCalendarEventDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken, pageBudget: pages);
            pages.AcceptItems(response.Value?.Count ?? 0);
            deletedProviderIds.AddRange((response.Value ?? [])
                .Where(item => item.Removed is not null)
                .Select(item => item.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!));
            // A delta checkpoint covers the whole page. Apply the budget between
            // requests so no returned checkpoint can skip an unconsumed page tail.
            events.AddRange((response.Value ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item.Id))
                .Where(item => item.Removed is null)
                .Select(ToCalendarEvent));
            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, "me/calendarView/delta", willFollow: events.Count < limit);
            deltaLink = response.ODataDeltaLink;
            if (deltaLink is not null)
                pages.ValidateCollectionRoute(deltaLink, "me/calendarView/delta");
            if (nextPath is null)
            {
                if (deltaLink is null)
                    throw new InvalidDataException("Microsoft Graph calendar delta ended without a resumable checkpoint.");
                return new GraphPimReadResult<CalendarEvent>(
                    events,
                    deltaLink,
                    "graph-odata-deltaLink",
                    true,
                    deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray());
            }
        }
        while (events.Count < limit && nextPath is not null);

        return new GraphPimReadResult<CalendarEvent>(
            events,
            IsComplete: nextPath is null,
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
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);

        do
        {
            pages.Admit(nextPath, contactsPath);
            var remaining = limit - contacts.Count;
            var response = await SendJsonAsync<GraphCollectionResponse<GraphContactDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken, pageBudget: pages);
            pages.AcceptItems(response.Value?.Count ?? 0);
            contacts.AddRange((response.Value ?? [])
                .Select(ToContact)
                .Where(contact => contact.EmailAddresses.Count > 0 || !string.IsNullOrWhiteSpace(contact.DisplayName))
                .Take(remaining));
            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, contactsPath, willFollow: contacts.Count < limit);
        }
        while (contacts.Count < limit && nextPath is not null);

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
        var savedLegacyLinks = ParseContactDeltaLinks(options.ContactsDeltaLink);
        var selectedFolderId = string.IsNullOrWhiteSpace(options.ContactFolderId)
            ? null
            : options.ContactFolderId!.Trim();
        // The old map has no scope witness. A selected-folder run must never
        // carry entries for other folders into its newly saved checkpoint.
        var folderDeltaLinks = selectedFolderId is null
            ? savedLegacyLinks
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var folderDeltaPaths = selectedFolderId is not null
            ? SelectedContactFolderDeltaPaths(selectedFolderId)
            : await RefreshedContactFolderDeltaPathsAsync(settings, accessToken, savedLegacyLinks,
                cancellationToken);
        if (folderDeltaPaths.Count > MaxGraphContactCursorFolders)
            throw new InvalidDataException("Microsoft Graph contact discovery exceeded its folder budget.");
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
        var inventoryRunId = Guid.NewGuid();
        var folderReads = new List<GraphContactFolderRead>(folderDeltaPaths.Count);
        var observedFolderIds = folderDeltaPaths.Keys.ToArray();
        foreach (var (folderId, path) in folderDeltaPaths)
            pages.ValidateCollectionRoute(path,
                $"me/contactFolders/{Uri.EscapeDataString(folderId)}/contacts/delta");

        foreach (var (folderId, firstDeltaPath) in folderDeltaPaths)
        {
            var nextPath = firstDeltaPath;
            var deltaCollectionPath =
                $"me/contactFolders/{Uri.EscapeDataString(folderId)}/contacts/delta";
            string? deltaLink = null;
            var orderedChanges = new List<GraphContactDeltaChange>();
            var issuanceId = Guid.NewGuid();
            var fetchedPage = false;
            do
            {
                if (contacts.Count >= limit)
                {
                    // Reaching the limit after a preceding folder does not
                    // attest a request for this unstarted folder.
                    var incompleteReads = fetchedPage
                        ? folderReads.Append(new GraphContactFolderRead(
                            folderId, orderedChanges.ToArray(), null, issuanceId,
                            StartedAtFolderDeltaPath: true)).ToArray()
                        : folderReads.ToArray();
                    return new GraphPimReadResult<Contact>(
                        contacts,
                        SerializeContactDeltaLinks(folderDeltaLinks),
                        folderDeltaLinks.Count == 0 ? null : "graph-contact-folder-deltaLinks",
                        false,
                        deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray(),
                        new GraphContactDeltaReadProvenance(settings.AccountId, selectedFolderId,
                            inventoryRunId, selectedFolderId is null, observedFolderIds,
                            incompleteReads));
                }

                pages.Admit(nextPath, deltaCollectionPath);
                var response = await SendJsonAsync<GraphCollectionResponse<GraphContactDto>>(
                    Request(HttpMethod.Get, nextPath, accessToken),
                    cancellationToken, pageBudget: pages);
                fetchedPage = true;
                var pageItems = response.Value ?? throw new InvalidDataException(
                    "Microsoft Graph contact delta page has no value collection.");
                pages.AcceptItems(pageItems.Count);
                if (pageItems.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id)))
                    throw new InvalidDataException("Microsoft Graph contact delta item has no stable provider ID.");
                // Keep the whole page before recording its folder delta link.
                // The next iteration enforces the budget before another request.
                foreach (var item in pageItems)
                {
                    if (item.Removed is not null)
                    {
                        deletedProviderIds.Add(item.Id!);
                        orderedChanges.Add(new GraphContactDeltaChange(
                            folderId, item.Id!, GraphContactDeltaChangeKind.Delete, null));
                        continue;
                    }

                    var contact = ToContact(item);
                    if (contact.EmailAddresses.Count > 0 || !string.IsNullOrWhiteSpace(contact.DisplayName))
                    {
                        contacts.Add(contact);
                        orderedChanges.Add(new GraphContactDeltaChange(
                            folderId, item.Id!, GraphContactDeltaChangeKind.Upsert, contact));
                    }
                }
                nextPath = response.ODataNextLink;
                pages.CheckContinuation(nextPath, deltaCollectionPath, willFollow: contacts.Count < limit);
                if (nextPath is not null && response.ODataDeltaLink is not null)
                    throw new InvalidDataException("Microsoft Graph contact delta page has both continuation and terminal links.");
                deltaLink = response.ODataDeltaLink;
                if (deltaLink is not null)
                    pages.ValidateCollectionRoute(deltaLink, deltaCollectionPath);
            }
            while (nextPath is not null);

            if (deltaLink is null)
                throw new InvalidDataException("Microsoft Graph contact delta ended without a resumable folder checkpoint.");
            folderDeltaLinks[folderId] = deltaLink;
            folderReads.Add(new GraphContactFolderRead(
                folderId, orderedChanges.ToArray(), deltaLink, issuanceId,
                StartedAtFolderDeltaPath: true));
        }

        var providerCursor = SerializeContactDeltaLinks(folderDeltaLinks);
        return new GraphPimReadResult<Contact>(
            contacts,
            providerCursor,
            string.IsNullOrWhiteSpace(providerCursor) ? null : "graph-contact-folder-deltaLinks",
            true,
            deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray(),
            new GraphContactDeltaReadProvenance(settings.AccountId, selectedFolderId,
                inventoryRunId, selectedFolderId is null, observedFolderIds,
                folderReads.ToArray()));
    }

    public Task<string?> UpsertCalendarEventAsync(
        GraphAccountSettings settings,
        string accessToken,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken) =>
        Task.FromException<string?>(new NotSupportedException(
            "Microsoft Graph calendar changes are paused until Tapal can verify the account, event family, and provider revision. Keep this event locally; no change was sent to Microsoft Graph."));

    public Task DeleteCalendarEventAsync(
        GraphAccountSettings settings,
        string accessToken,
        string eventId,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Microsoft Graph calendar changes are paused until Tapal can verify the account, event family, and provider revision. Keep this event locally; no deletion was sent to Microsoft Graph."));

    public Task<string?> UpsertContactAsync(
        GraphAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<string?>(new GraphContactMutationHeldException());
    }

    public async Task<IReadOnlyList<GraphContactFolderInfo>> ListContactFoldersAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var folders = new List<GraphContactFolderInfo>();
        var seenFolderIds = new HashSet<string>(StringComparer.Ordinal);
        var nextPath = "me/contactFolders?$top=100&$select=id,displayName";
        var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
        do
        {
            pages.Admit(nextPath, "me/contactFolders");
            var response = await SendJsonAsync<GraphCollectionResponse<GraphContactFolderDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken, pageBudget: pages);
            var returned = response.Value ?? throw new InvalidDataException(
                "Microsoft Graph contact folder page has no value collection.");
            pages.AcceptItems(returned.Count);
            foreach (var folder in returned)
            {
                if (folder is null || string.IsNullOrWhiteSpace(folder.Id) ||
                    folder.Id.Length > MaxGraphCursorCharacters || !seenFolderIds.Add(folder.Id))
                    throw new InvalidDataException("Microsoft Graph contact folder inventory has a missing, oversized or duplicate id.");
                folders.Add(new GraphContactFolderInfo(
                    folder.Id,
                    string.IsNullOrWhiteSpace(folder.DisplayName) ? "Contacts" : folder.DisplayName!));
            }
            nextPath = response.ODataNextLink;
            pages.CheckContinuation(nextPath, "me/contactFolders");
        }
        while (nextPath is not null);

        return folders;
    }

    public Task DeleteContactAsync(
        GraphAccountSettings settings,
        string accessToken,
        string contactId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(new GraphContactMutationHeldException());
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

        using var request = Request(
            HttpMethod.Get,
            $"me/contacts/{Uri.EscapeDataString(contact.ExternalUid)}/photo/$value",
            accessToken);
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request, GraphSmallBodyDeadline, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ProviderAuthenticationRejectedException("microsoft-graph", "Microsoft Graph");
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            throw new GraphRateLimitException(GraphRetryAfter(response));
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Microsoft Graph contact photo returned HTTP {(int)response.StatusCode}.");
        }

        using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyDeadline.CancelAfter(GraphSmallBodyDeadline);
        ContactPhotoDownload? download = null;
        try
        {
            download = await ContactPhotoResponseReader.ReadAsync(response, bodyDeadline.Token);
            bodyDeadline.Token.ThrowIfCancellationRequested();
            return download;
        }
        catch (OperationCanceledException error)
        {
            if (download is not null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(download.Bytes);
            if (!cancellationToken.IsCancellationRequested)
                throw new TimeoutException("Microsoft Graph contact-photo response body timed out or was canceled without caller cancellation.", error);
            throw;
        }
    }

    private async Task<byte[]> ReadRawMimeAsync(
        string messageId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = Request(
            HttpMethod.Get, $"me/messages/{Uri.EscapeDataString(messageId)}/$value", accessToken);
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request, GraphLargeBodyDeadline, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, messageRequired: true);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("Microsoft Graph returned an unsupported raw-message status.");
        ValidateGraphSuccessFraming(response, GraphRawMimeContent.MaximumRawBytes, "raw-message");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(GraphLargeBodyDeadline);
        byte[]? raw = null;
        try
        {
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                raw = await ReadGraphBoundedBytesAsync(stream, GraphRawMimeContent.MaximumRawBytes,
                    "raw-message", deadline.Token, response.Content.Headers.ContentLength);
                if (response.Content.Headers.ContentLength is long declared && declared != raw.LongLength)
                    throw new InvalidDataException("Microsoft Graph raw-message response length does not match its declaration.");
            }
            deadline.Token.ThrowIfCancellationRequested();
            return raw;
        }
        catch (OperationCanceledException error) when
            (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            if (raw is not null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(raw);
            throw new TimeoutException("Microsoft Graph raw-message response body exceeded its read deadline.", error);
        }
        catch
        {
            if (raw is not null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(raw);
            throw;
        }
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

    private Task<HttpResponseMessage> SendAdmittedHeadersAsync(
        HttpRequestMessage request, CancellationToken cancellationToken,
        IObservedHttpResponseObservation? observation = null)
    {
        hostAccessAdmission?.Invoke(cancellationToken);
        return ObservedHttpResponseAdmission.SendHeadersAsync(
            httpClient, request, cancellationToken, observation);
    }

    private HttpRequestMessage Request(
        HttpMethod method,
        string relativePath,
        string accessToken,
        object? body = null)
    {
        var requestUri = ResolveBearerRequestUri(relativePath);
        var request = new HttpRequestMessage(method, requestUri);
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

    private Uri ResolveBearerRequestUri(string relativePath)
    {
        Uri resolved;
        if (!string.Equals(relativePath, "/oidc/userinfo", StringComparison.Ordinal))
        {
            resolved = ProviderBearerRequestUriAdmission.Resolve(baseUri, relativePath);
        }
        else
        {
            // Graph's UserInfo endpoint is rooted outside /v1.0/. Admit the
            // configured API root first, then allow only this exact path on its
            // already-admitted scheme, host and port before attaching the bearer.
            var admittedApiRoute = ProviderBearerRequestUriAdmission.Resolve(baseUri, "me");
            var userInfoUri = new Uri(admittedApiRoute, relativePath);
            if (!string.Equals(userInfoUri.Scheme, admittedApiRoute.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(userInfoUri.IdnHost, admittedApiRoute.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                userInfoUri.Port != admittedApiRoute.Port ||
                userInfoUri.UserInfo.Length != 0 || userInfoUri.Query.Length != 0 ||
                userInfoUri.Fragment.Length != 0 ||
                !string.Equals(userInfoUri.AbsolutePath, "/oidc/userinfo", StringComparison.Ordinal))
                throw new InvalidOperationException("Graph UserInfo request left the configured API authority.");

            resolved = userInfoUri;
        }

        if (custodyMode == GraphTransportCustodyMode.AppOwnedFactory)
        {
            var decision = GraphOriginCustodyPolicy.ValidateOriginEndpoint(resolved, custodyMode);
            if (!decision.Admitted)
                throw new InvalidOperationException(decision.GuaranteeNotice);
        }

        return resolved;
    }

    private async Task<T> SendJsonAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        bool messageRequired = false,
        int maximumResponseBytes = MaxGraphJsonResponseBytes,
        GraphPageBudget? pageBudget = null,
        bool caseInsensitiveAllProperties = false,
        HttpStatusCode? requiredSuccessStatus = null)
    {
        using var requestOwner = request;
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request,
            maximumResponseBytes > MaxGraphJsonResponseBytes
                ? GraphLargeBodyDeadline : GraphSmallBodyDeadline,
            cancellationToken);
        if (custodyMode == GraphTransportCustodyMode.AppOwnedFactory)
        {
            var originDecision = GraphOriginCustodyPolicy.ValidateResponseOrigin(
                request.RequestUri!,
                (int)response.StatusCode,
                response.RequestMessage?.RequestUri ?? response.Headers.Location,
                custodyMode);
            if (!originDecision.Admitted)
                throw new InvalidOperationException(originDecision.GuaranteeNotice);
        }
        await EnsureSuccessAsync(response, cancellationToken, messageRequired);
        if (requiredSuccessStatus is { } expected && response.StatusCode != expected)
            throw new InvalidDataException($"Microsoft Graph returned HTTP {(int)response.StatusCode}; settings required HTTP {(int)expected}.");
        return await ReadBoundedGraphJsonAsync(response, JsonTypeInfo<T>(),
            maximumResponseBytes, cancellationToken, pageBudget,
            caseInsensitiveAllProperties: caseInsensitiveAllProperties);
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
        using var requestOwner = request;
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request, GraphSmallBodyDeadline, cancellationToken);
        if (custodyMode == GraphTransportCustodyMode.AppOwnedFactory)
        {
            var originDecision = GraphOriginCustodyPolicy.ValidateResponseOrigin(
                request.RequestUri!,
                (int)response.StatusCode,
                response.RequestMessage?.RequestUri ?? response.Headers.Location,
                custodyMode);
            if (!originDecision.Admitted)
                throw new InvalidOperationException(originDecision.GuaranteeNotice);
        }
        await EnsureSuccessAsync(response, cancellationToken, messageRequired);
    }

    private static Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken,
        bool messageRequired = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (response.IsSuccessStatusCode)
        {
            return Task.CompletedTask;
        }

        // The observed status and Retry-After are enough to classify the
        // failure. Never read, retain, or surface an untrusted provider error
        // body or ReasonPhrase; those can contain private mail or HTML.
        throw GraphResponseFailure(response, messageRequired);
    }

    private static Exception GraphResponseFailure(HttpResponseMessage response, bool messageRequired)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return new ProviderAuthenticationRejectedException("microsoft-graph", "Microsoft Graph");
        }

        if (messageRequired && response.StatusCode == HttpStatusCode.NotFound)
        {
            return new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            return new GraphRateLimitException(GraphRetryAfter(response));
        }

        return new InvalidOperationException($"Microsoft Graph returned HTTP {(int)response.StatusCode}. Review the account and retry.");
    }

    private static TimeSpan? GraphRetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        // Relative delay is authoritative if both representations are present.
        if (retry?.Delta is { } delta)
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retry?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        }

        return null;
    }

    private static GraphMessageSummary ToSummary(GraphMessageDto message)
    {
        var hasKnownDate = TryParseGraphReceivedDateTime(message.ReceivedDateTime, out var receivedAt);
        return new GraphMessageSummary(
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
            Date: hasKnownDate ? receivedAt : DateTimeOffset.UnixEpoch,
            IsRead: message.IsRead,
            IsFlagged: string.Equals(message.Flag?.FlagStatus, "flagged", StringComparison.OrdinalIgnoreCase),
            HasAttachments: message.HasAttachments,
            CategoryIds: message.Categories ?? [],
            HasExplicitCategoryArray: message.Categories is not null)
        { HasKnownDate = hasKnownDate };
    }

    private static bool TryParseGraphReceivedDateTime(string? value, out DateTimeOffset receivedAt)
    {
        receivedAt = default;
        // A Graph receivedDateTime must be an explicit ISO timestamp with a zone.
        // Invariant TryParse alone also accepts date-only and locale-like strings.
        if (value is null || value.Length is < 20 or > 40) return false;
        ReadOnlySpan<char> text = value.AsSpan();
        if (text[4] != '-' || text[7] != '-' || text[10] != 'T' ||
            text[13] != ':' || text[16] != ':') return false;
        for (var index = 0; index < 19; index++)
            if (index is not (4 or 7 or 10 or 13 or 16) && !char.IsAsciiDigit(text[index]))
                return false;

        int zoneStart;
        if (text[^1] == 'Z')
            zoneStart = text.Length - 1;
        else
        {
            zoneStart = text.Length - 6;
            if (zoneStart < 19 || text[zoneStart] is not ('+' or '-') ||
                text[zoneStart + 3] != ':' ||
                !char.IsAsciiDigit(text[zoneStart + 1]) ||
                !char.IsAsciiDigit(text[zoneStart + 2]) ||
                !char.IsAsciiDigit(text[zoneStart + 4]) ||
                !char.IsAsciiDigit(text[zoneStart + 5])) return false;
        }

        if (zoneStart > 19)
        {
            var fractionDigits = zoneStart - 20;
            if (text[19] != '.' || fractionDigits is < 1 or > 7) return false;
            for (var index = 20; index < zoneStart; index++)
                if (!char.IsAsciiDigit(text[index])) return false;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out receivedAt);
    }

    // Direct callers retain their own mutable arrays. Capture finite private
    // bytes before base64 conversion; the resulting Graph DTO owns strings and
    // cannot observe later caller writes. Callers must not mutate during capture.
    private static GraphOutgoingMessage CaptureOutgoingMessage(
        GraphDraftRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var lists = OutboundQueuePayloadAdmission.Capture(
            request.From, request.To, request.Cc, request.Bcc,
            request.Subject, request.PlainTextBody, request.HtmlBody,
            request.ClientOperationId, request.Attachments,
            static attachment => new OutboundQueuePayloadAdmission.AttachmentFields(
                attachment.Id, attachment.FileName, attachment.ContentType, attachment.Content),
            static fields => new GraphAttachment(fields.Id!, fields.FileName!, fields.ContentType!, fields.Content!),
            requireAttachmentId: true, draftsFolderProviderPath: null,
            requireDraftsFolder: false, token: cancellationToken);
        var admitted = request with
        {
            To = lists.To, Cc = lists.Cc, Bcc = lists.Bcc,
            Attachments = lists.Attachments
        };
        cancellationToken.ThrowIfCancellationRequested();
        var outgoing = ToOutgoingMessage(admitted);
        cancellationToken.ThrowIfCancellationRequested();
        return outgoing;
    }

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
            Start: calendarEvent.Temporal is null ? ToGraphDateTime(calendarEvent.StartsAt, calendarEvent.TimeZoneId)
                : new GraphDateTimeTimeZone(calendarEvent.StartsAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), "UTC"),
            End: calendarEvent.Temporal is null ? ToGraphDateTime(calendarEvent.EndsAt, calendarEvent.TimeZoneId)
                : new GraphDateTimeTimeZone(calendarEvent.EndsAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), "UTC"),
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

    private static GraphContactFolderDeltaStartPath ContactFolderDeltaStartPath(string folderId) =>
        new(
            folderId,
            $"me/contactFolders/{Uri.EscapeDataString(folderId)}/contacts/delta?$select=id,displayName,emailAddresses,companyName,personalNotes");

    private static Dictionary<string, string> SelectedContactFolderDeltaPaths(
        string selectedFolderId)
    {
        // A legacy map key is not evidence that its opaque link was issued for
        // this selected folder. Re-read the exact folder from its start path.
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

    private async Task<Dictionary<string, string>> RefreshedContactFolderDeltaPathsAsync(
        GraphAccountSettings settings, string accessToken,
        IReadOnlyDictionary<string, string> savedLinks, CancellationToken cancellationToken)
    {
        // A valid saved map is not a live folder inventory. The complete,
        // bounded folder list is checked before any folder delta page is read.
        var discovered = await ListContactFolderDeltaStartPathsAsync(settings, accessToken, cancellationToken);
        if (discovered.Count > MaxGraphContactCursorFolders)
            throw new InvalidDataException("Microsoft Graph contact discovery exceeded its folder budget.");
        var starts = discovered.ToDictionary(
            folder => folder.FolderId, folder => folder.DeltaPath, StringComparer.Ordinal);
        foreach (var savedFolderId in savedLinks.Keys)
            if (!starts.ContainsKey(savedFolderId))
                throw new InvalidDataException("A saved Microsoft Graph contact folder is absent from the refreshed inventory.");
        // Preserve legacy keys for missing-folder review, but never replay the
        // legacy URLs: same-origin validation cannot prove their folder binding.
        return starts.ToDictionary(
            item => item.Key,
            item => item.Value,
            StringComparer.Ordinal);
    }

    private Dictionary<string, string> ParseContactDeltaLinks(string? providerState)
    {
        if (providerState is null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
        if (string.IsNullOrWhiteSpace(providerState) || providerState.Length > MaxGraphContactCursorStateCharacters)
            throw new InvalidDataException("Microsoft Graph contact cursor state exceeds its size limit.");

        try
        {
            var utf8 = new UTF8Encoding(false, true);
            if (utf8.GetByteCount(providerState) > MaxGraphContactCursorStateCharacters)
                throw new InvalidDataException("Microsoft Graph contact cursor state exceeds its byte limit.");
            var bytes = utf8.GetBytes(providerState);
            RejectDuplicateGraphJsonProperties(bytes, CancellationToken.None,
                caseInsensitiveRootProperties: true);
            var state = JsonSerializer.Deserialize(bytes.AsSpan(), JsonTypeInfo<GraphContactDeltaCursorState>());
            var links = state?.Folders ?? throw new InvalidDataException(
                "Microsoft Graph contact cursor has no folder map.");
            ValidateGraphContactCursorState(links);
            var pages = new GraphPageBudget(baseUri, MaxGraphListPages);
            foreach (var path in links.Values)
                pages.ValidateCursor(path);
            return new Dictionary<string, string>(links, StringComparer.Ordinal);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Microsoft Graph contact cursor state is malformed.", error);
        }
        catch (EncoderFallbackException error)
        {
            throw new InvalidDataException("Microsoft Graph contact cursor state has invalid Unicode.", error);
        }
    }

    private static string? SerializeContactDeltaLinks(IReadOnlyDictionary<string, string> links)
    {
        if (links.Count == 0) return null;
        ValidateGraphContactCursorState(links);
        var serialized = JsonSerializer.Serialize(
            new GraphContactDeltaCursorState(links.ToDictionary(
                item => item.Key, item => item.Value, StringComparer.Ordinal)),
            JsonTypeInfo<GraphContactDeltaCursorState>());
        if (serialized.Length > MaxGraphContactCursorStateCharacters)
            throw new InvalidDataException("Microsoft Graph contact cursor state exceeds its size limit.");
        if (new UTF8Encoding(false, true).GetByteCount(serialized) > MaxGraphContactCursorStateCharacters)
            throw new InvalidDataException("Microsoft Graph contact cursor state exceeds its byte limit.");
        return serialized;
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

    private sealed record GraphContactFolderDto(
        string? Id, string? DisplayName, string? ParentFolderId = null);

    private sealed record GraphContactFolderDeltaStartPath(string FolderId, string DeltaPath);

    private sealed record GraphContactDeltaCursorState(
        [property: JsonPropertyName("Folders")] Dictionary<string, string>? Folders);

    private sealed record GraphContactDto(
        string? Id,
        string? DisplayName,
        IReadOnlyList<GraphEmailAddressDto>? EmailAddresses,
        string? CompanyName,
        string? PersonalNotes,
        [property: JsonPropertyName("@removed")] GraphRemovedDto? Removed,
        string? ParentFolderId = null);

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
    [JsonSerializable(typeof(GraphDraftCreateResponse))]
    [JsonSerializable(typeof(GraphTrackedSentDto))]
    [JsonSerializable(typeof(GraphSelectedWebRouteDto))]
    [JsonSerializable(typeof(GraphCalendarEventResponse))]
    [JsonSerializable(typeof(GraphContactDto))]
    [JsonSerializable(typeof(GraphSendMailRequest))]
    [JsonSerializable(typeof(GraphOutgoingMessage))]
    [JsonSerializable(typeof(GraphMoveRequest))]
    [JsonSerializable(typeof(GraphTranslateExchangeIdsRequest))]
    [JsonSerializable(typeof(GraphReadPatch))]
    [JsonSerializable(typeof(GraphFlagPatch))]
    [JsonSerializable(typeof(GraphCategoriesPatch))]
    [JsonSerializable(typeof(GraphCalendarEventRequest))]
    [JsonSerializable(typeof(GraphContactDeltaCursorState))]
    [JsonSerializable(typeof(GraphAutomaticRepliesDto))]
    [JsonSerializable(typeof(GraphMailboxAutomaticReplyResponse))]
    [JsonSerializable(typeof(GraphMailboxAutomaticReplyUpdate))]
    private sealed partial class GraphHttpJsonSerializerContext : JsonSerializerContext;
}
