using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MimeKit;
using MimeKit.Utils;
using Innvt.Framework.Core.Transport;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Providers.Shared;
using DomainMimePart = Tapal.Core.Domain.MimePart;

namespace Tapal.Providers.Gmail;

/// <summary>
/// Gmail, Calendar, and People API adapter. Bearer requests are admitted against
/// their configured API roots before send. A caller-injected <see cref="HttpClient"/>
/// and alternate service roots are caller-trusted: this type cannot disable that
/// handler's redirects, cookies, or request rewrites and does not authenticate the
/// network peer. Tapal's production/design factories provide their own no-redirect,
/// no-cookie transports with the default service roots.
/// </summary>
public sealed partial class GmailHttpApiClient : IGmailApiClient, IGmailMessageWindowClient, IGmailMessagePageClient, IGmailOperationReconciliationClient, IGmailOperationStateClient, IGmailPersonalInformationStateClient, IGmailCompleteContactImportProgressClient, IGmailContactPhotoClient, IGmailAdmittedContactWriteClient
{
    private const int GmailMaximumMessageListPageSize = 500;
    private const int GmailMaximumMessagePageJsonBytes = 16 * 1024 * 1024;
    private const int GmailJsonMaximumPageBytes = 2 * 1024 * 1024;
    private const int GmailJsonMaximumSimpleBytes = MailSubscriptionCurrentActionsFormat.MaximumRequiredReadVerificationResponseBytes;
    private const int PimMaximumTotalBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan GmailJsonResponseDeadline = TimeSpan.FromMinutes(2);
    private const int PimMaximumPageSize = 100;
    private const int PimMaximumPages = 100;
    private const int PimMaximumProviderRecords = 10_000;
    private const int PimMaximumTokenCharacters = 4096;
    private const int PimMaximumErrorInfoBytes = 32 * 1024;
    private const int PimMaximumEvents = 2500;
    private const int PimMaximumContacts = 1000;
    private const int ContactImportPageSize = 100;
    private const int ContactImportMaximumPages = 100;
    private const int ContactImportMaximumPageBytes = 2 * 1024 * 1024;
    private const int ContactImportMaximumTotalBytes = 16 * 1024 * 1024;
    private const string ContactPersonFields = "names,emailAddresses,organizations,biographies,metadata";
    private const string ContactUpdatePersonFields = "names,emailAddresses,organizations,biographies";
    private static readonly HttpClient DefaultPhotoHttpClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });
    private static readonly HttpClient DefaultIdentityHttpClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });

    private readonly HttpClient httpClient;
    private readonly HttpClient photoHttpClient;
    private readonly HttpClient identityHttpClient;
    private readonly Action<CancellationToken>? hostAccessAdmission;
    private readonly Uri baseUri;
    private readonly Uri calendarBaseUri;
    private readonly Uri peopleBaseUri;

    /// <summary>Creates an adapter with caller-owned HTTP transports and optional API roots.</summary>
    /// <param name="httpClient">Caller-owned bearer transport. The caller must control its
    /// redirect, cookie, handler and endpoint policy; Tapal does not dispose it.</param>
    /// <param name="baseUri">Optional caller-trusted Gmail API root. Bearer requests require an absolute HTTP(S) directory URI without userinfo, query, or fragment.</param>
    /// <param name="calendarBaseUri">Optional caller-trusted Calendar API directory root under the same request-admission rules.</param>
    /// <param name="peopleBaseUri">Optional caller-trusted People API directory root under the same request-admission rules.</param>
    /// <param name="photoHttpClient">Optional caller-owned token-free photo transport; its
    /// handler policy remains the caller's responsibility.</param>
    /// <param name="identityHttpClient">Optional caller-owned bearer identity transport;
    /// its redirect and cookie policy remains the caller's responsibility.</param>
    /// <param name="hostAccessAdmission">Optional owner-supplied host policy checked
    /// with the caller's or linked deadline token before any provider send;
    /// omitted for caller-owned provider/test clients.</param>
    public GmailHttpApiClient(
        HttpClient httpClient,
        Uri? baseUri = null,
        Uri? calendarBaseUri = null,
        Uri? peopleBaseUri = null,
        HttpClient? photoHttpClient = null,
        HttpClient? identityHttpClient = null,
        Action<CancellationToken>? hostAccessAdmission = null)
    {
        this.httpClient = httpClient;
        this.hostAccessAdmission = hostAccessAdmission;
        this.photoHttpClient = photoHttpClient ?? DefaultPhotoHttpClient;
        this.identityHttpClient = identityHttpClient ?? DefaultIdentityHttpClient;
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

        var labels = response.Labels;
        if (labels is null || labels.Count is < 1 or > 4096)
            throw new InvalidDataException("Gmail returned no admitted label inventory.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in labels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (label is null || string.IsNullOrWhiteSpace(label.Id) || label.Id.Length > 4096 ||
                string.IsNullOrWhiteSpace(label.Name) || label.Name.Length > 4096 ||
                string.IsNullOrWhiteSpace(label.Type) || label.Type.Length > 4096 ||
                !seen.Add(label.Id))
                throw new InvalidDataException("Gmail returned a missing or repeated label identity.");
        }
        return labels.Select(label => new GmailLabel(
            label.Id!, label.Name!, label.Type!, label.Color?.BackgroundColor)).ToArray();
    }

    public async Task<IReadOnlyList<GmailMessageSummary>> ListMessageSummariesAsync(
        GmailAccountSettings settings,
        string accessToken,
        string labelId,
        int limit,
        string? searchQuery,
        CancellationToken cancellationToken) =>
        (await ListMessageWindowAsync(settings, accessToken, labelId, limit,
            searchQuery, cancellationToken)).Summaries;

    public async Task<GmailMessageSummaryWindow> ListMessageWindowAsync(
        GmailAccountSettings settings,
        string accessToken,
        string labelId,
        int limit,
        string? searchQuery,
        CancellationToken cancellationToken)
    {
        var page = await ListMessagePageAsync(settings, accessToken, labelId, limit,
            searchQuery, null, GmailMaximumMessagePageJsonBytes, cancellationToken);
        return new GmailMessageSummaryWindow(page.Summaries, page.NextPageToken is not null);
    }

    public async Task<GmailMessageSummaryPage> ListMessagePageAsync(
        GmailAccountSettings settings,
        string accessToken,
        string labelId,
        int limit,
        string? searchQuery,
        string? pageToken,
        int maximumJsonBytes,
        CancellationToken cancellationToken)
    {
        if (limit is < 1 or > GmailMaximumMessageListPageSize ||
            string.IsNullOrWhiteSpace(labelId) || labelId.Length > 4096 ||
            maximumJsonBytes is < 1 or > GmailMaximumMessagePageJsonBytes ||
            (pageToken is not null && (string.IsNullOrWhiteSpace(pageToken) || pageToken.Length > 4096)))
            throw new InvalidDataException("Gmail message-summary page exceeds its admitted scope.");
        var query = $"labelIds={Uri.EscapeDataString(labelId)}&maxResults={limit.ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(searchQuery))
            query += $"&q={Uri.EscapeDataString(searchQuery)}";
        if (pageToken is not null)
            query += $"&pageToken={Uri.EscapeDataString(pageToken)}";

        var (list, listBytes) = await SendJsonWithBytesAsync<GmailMessageListResponse>(
            Request(HttpMethod.Get, $"users/me/messages?{query}", accessToken),
            cancellationToken, Math.Min(maximumJsonBytes, GmailJsonMaximumPageBytes));
        var references = list.Messages ?? [];
        if (references.Count > limit || list.NextPageToken?.Length > 4096 ||
            (list.NextPageToken is not null && string.IsNullOrWhiteSpace(list.NextPageToken)) ||
            (references.Count == 0 && list.NextPageToken is not null))
            throw new InvalidDataException("Gmail returned an invalid bounded message page.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var summaries = new List<GmailMessageSummary>(references.Count);
        var jsonBytes = listBytes;
        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference is null || string.IsNullOrWhiteSpace(reference.Id) ||
                reference.Id.Length > 4096 || !seen.Add(reference.Id))
                throw new InvalidDataException("Gmail returned a missing or repeated message-reference identity.");
            if (jsonBytes >= maximumJsonBytes)
                throw new InvalidDataException("Gmail message page exceeded its aggregate JSON byte budget.");
            var (message, messageBytes) = await ReadMessageDtoWithBytesAsync(
                reference.Id, "metadata", accessToken, cancellationToken,
                Math.Min(maximumJsonBytes - jsonBytes, GmailJsonMaximumPageBytes));
            jsonBytes = checked(jsonBytes + messageBytes);
            summaries.Add(ToSummary(message, settings, reference.Id));
        }

        return new GmailMessageSummaryPage(summaries, list.NextPageToken, jsonBytes);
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
            Summary: ToSummary(message, settings, messageId),
            PlainTextBody: ExtractBody(parts, "text/plain"),
            HtmlBody: ExtractBody(parts, "text/html"),
            RawMime: raw,
            Parts: parts.Select((part, index) => new DomainMimePart(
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
        var requiredReadLimit = Tapal.Data.Store.OperationReplayCompletionFlight.TakeRequiredSubscriptionReadResponseLimit(
            MailProviderKind.Gmail, messageId);
        if (requiredReadLimit is { } selectedLimit && selectedLimit != GmailJsonMaximumSimpleBytes)
            throw new InvalidOperationException("The original Read response bound is unavailable.");
        using var request = Request(
            HttpMethod.Get,
            $"users/me/messages/{Uri.EscapeDataString(messageId)}?format=metadata&fields=id,labelIds",
            accessToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(GmailJsonResponseDeadline);
        try
        {
            using var response = await SendAdmittedHeadersAsync(request, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new GmailMessageState(Exists: false, LabelIds: []);
            await EnsureSuccessAsync(response, deadline.Token);
            var (message, _) = await ReadJsonResponseAsync<GmailMessageDto>(
                response, HttpMethod.Get, GmailJsonMaximumSimpleBytes,
                deadline.Token,admitBeforeModel:requiredReadLimit is null ? null :
                    Tapal.Data.Store.OperationReplayCompletionFlight.AdmitRequiredSubscriptionReadJson);
            if (!string.Equals(message.Id, messageId, StringComparison.Ordinal))
                throw new InvalidDataException("Gmail returned a different message-state identity.");
            if (message.LabelIds is { Count: > 4096 } ||
                message.LabelIds?.Any(label => string.IsNullOrWhiteSpace(label) || label.Length > 4096) == true)
                throw new InvalidDataException("Gmail returned an invalid message-state label scope.");
            return new GmailMessageState(Exists: true, LabelIds: message.LabelIds ?? [])
            {
                HasPositiveReadObservation = requiredReadLimit is not null && message.LabelIds is not null &&
                    !message.LabelIds.Contains("UNREAD", StringComparer.Ordinal)
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Gmail message-state response timed out or was canceled without caller cancellation.");
        }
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
                new GmailRawMessageRequest(ToRawMime(request, cancellationToken, MimeBoundaryCandidateFactoryForTests))),
            cancellationToken,
            GmailJsonMaximumSimpleBytes);
        if (string.IsNullOrWhiteSpace(response.Id) || response.Id.Length > 4096)
            throw new InvalidDataException("Gmail send acknowledgement has no bounded message identity; reconcile before retrying.");

        return new GmailSendResult(
            Sent: true,
            ProviderMessageId: response.Id,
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
            cancellationToken,
            GmailJsonMaximumSimpleBytes);
        var references = response.Messages ?? [];
        if (references.Count > 2 || response.NextPageToken?.Length > 4096 ||
            references.Any(reference => reference is null || string.IsNullOrWhiteSpace(reference.Id) ||
                reference.Id.Length > 4096))
            throw new InvalidDataException("Gmail operation-identity search is outside its admitted scope.");
        if (references.Count == 0 && !string.IsNullOrWhiteSpace(response.NextPageToken))
            throw new InvalidDataException("Gmail operation-identity search has an incomplete empty page.");
        return references.Count > 0;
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
        GmailMessageListResponse response;
        try
        {
            response = await SendFallbackJsonAsync<GmailMessageListResponse>(
                Request(HttpMethod.Get,
                    $"users/me/messages?maxResults={candidateLimit + 1}&q={Uri.EscapeDataString(query)}",
                    accessToken), cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }
        var references = response.Messages ?? [];
        if (!string.IsNullOrWhiteSpace(response.NextPageToken) || references.Count > candidateLimit)
        {
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }

        var exactMatches = 0;
        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference is null || string.IsNullOrWhiteSpace(reference.Id) || reference.Id.Length > 4096)
            {
                return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
            }

            DateTimeOffset? timestamp;
            try
            {
                timestamp = await ReadFallbackTimestampAsync(reference.Id, accessToken, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException or ProviderMessageNotFoundException)
            {
                return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
            }
            if (timestamp is null)
                return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: false);
            if (timestamp < criteria.WindowStart || timestamp > criteria.WindowEnd)
                continue;

            ProviderOperationFallbackCandidateResult match;
            try
            {
                using var raw = await GetFallbackRawMimeAsync(settings, accessToken,
                    reference.Id, cancellationToken);
                match = ProviderOperationFallbackFingerprint.Evaluate(criteria,
                    raw.RawMime, timestamp.Value, cancellationToken);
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

    private async Task<DateTimeOffset?> ReadFallbackTimestampAsync(string messageId,
        string accessToken, CancellationToken cancellationToken)
    {
        var message = await SendFallbackJsonAsync<GmailMessageDto>(
            Request(HttpMethod.Get,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}?format=metadata&metadataHeaders=Date&fields=id,internalDate,payload(headers)",
                accessToken), cancellationToken);
        if (!string.Equals(message.Id, messageId, StringComparison.Ordinal)) return null;
        if (long.TryParse(message.InternalDate, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var milliseconds))
        {
            try { return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        var dateHeader = Header(HeaderMap(message.Payload), "Date");
        return DateTimeOffset.TryParse(dateHeader, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
    }

    private async Task<T> SendFallbackJsonAsync<T>(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using (request)
        using (var response = await SendGmailSmallHeadersWithDeadlineAsync(request, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
                throw GmailRawResponseFailure(response);
            return await ProviderFallbackJsonResponseReader.ReadAsync(
                response, JsonTypeInfo<T>(), cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendGmailSmallHeadersWithDeadlineAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        HttpResponseMessage? response = null;
        try
        {
            response = await SendAdmittedHeadersAsync(request, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return response;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            response?.Dispose();
            throw new TimeoutException(deadline.IsCancellationRequested
                ? "Gmail response headers exceeded their read deadline."
                : "Gmail header transport timed out or was canceled without caller cancellation.", error);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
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
                new GmailDraftCreateRequest(new GmailRawMessageRequest(ToRawMime(request, cancellationToken, MimeBoundaryCandidateFactoryForTests)))),
            cancellationToken,
            GmailJsonMaximumSimpleBytes);
        if (string.IsNullOrWhiteSpace(response.Id) || response.Id.Length > 4096)
            throw new InvalidDataException("Gmail draft acknowledgement has no bounded identity; reconcile before retrying.");
        return response.Id;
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
        if (options.MaxEvents is < 1 or > PimMaximumEvents ||
            options.CalendarSyncToken?.Length > PimMaximumTokenCharacters)
            throw new InvalidDataException("Gmail calendar sync options exceed the admitted traversal scope.");

        var events = new List<CalendarEvent>(Math.Min(options.MaxEvents, 256));
        var deletedProviderIds = new List<string>();
        var seenPageTokens = new HashSet<string>(StringComparer.Ordinal);
        var seenResourceIds = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        string? nextSyncToken = null;
        var usesSyncToken = !string.IsNullOrWhiteSpace(options.CalendarSyncToken);
        var requested = Math.Min(options.MaxEvents, PimMaximumPageSize);
        var pages = 0;
        var providerRecords = 0;
        var totalBytes = 0;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++pages > PimMaximumPages)
                throw new InvalidDataException("Gmail calendar traversal exceeded its page limit; no partial inventory was published.");
            var queryParts = new List<string>
            {
                $"maxResults={requested.ToString(CultureInfo.InvariantCulture)}",
                "singleEvents=false"
            };
            if (usesSyncToken)
                queryParts.Add($"syncToken={Uri.EscapeDataString(options.CalendarSyncToken!)}");
            else
            {
                // Selected PIM uses a durable, unfiltered primary-calendar query.
                // Google does not permit timeMin/timeMax with a later syncToken.
                if (!options.UnfilteredPrimaryCalendar)
                {
                    queryParts.Add($"timeMin={Uri.EscapeDataString(ToProviderInstant(options.StartsAfter))}");
                    queryParts.Add($"timeMax={Uri.EscapeDataString(ToProviderInstant(options.EndsBefore))}");
                    queryParts.Add("showDeleted=false");
                }
                // Query shape 2 leaves showDeleted at Google's default on the
                // initial read and uses the same explicit parameter set when
                // resuming with syncToken. Prior shape-1 checkpoints are held.
            }
            if (pageToken is not null)
                queryParts.Add($"pageToken={Uri.EscapeDataString(pageToken)}");

            var (response, pageBytes) = await SendJsonWithBytesAsync<GmailCalendarEventsResponse>(
                CalendarRequest(HttpMethod.Get, $"calendars/primary/events?{string.Join('&', queryParts)}", accessToken),
                cancellationToken, expiredSyncTokenResource: usesSyncToken ? GmailPimSyncResource.Calendar : null,
                permissionResource: GmailPimSyncResource.Calendar);
            if (totalBytes > PimMaximumTotalBytes - pageBytes)
                throw new InvalidDataException("Gmail calendar traversal exceeded its aggregate response limit.");
            totalBytes += pageBytes;
            var rows = response.Items ?? [];
            if (rows.Count > requested || providerRecords > PimMaximumProviderRecords - rows.Count)
                throw new InvalidDataException("Gmail calendar returned more records than the admitted page scope.");
            providerRecords += rows.Count;
            foreach (var item in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item is null || string.IsNullOrWhiteSpace(item.Id) ||
                    item.Id.Length > PimMaximumTokenCharacters || !seenResourceIds.Add(item.Id))
                    throw new InvalidDataException("Gmail calendar returned a missing or repeated event identity.");
                if (string.Equals(item.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                    deletedProviderIds.Add(item.Id);
                else
                {
                    if (events.Count >= options.MaxEvents)
                        throw new InvalidDataException("Gmail calendar exceeds the admitted event scope; no partial inventory was published.");
                    events.Add(ToCalendarEvent(item));
                }
            }
            pageToken = AdmitPimContinuation(response.NextPageToken, seenPageTokens);
            nextSyncToken = AdmitPimSyncToken(response.NextSyncToken);
            if (pageToken is not null && events.Count >= options.MaxEvents)
                throw new InvalidDataException("Gmail calendar has more pages than the admitted item scope; no partial inventory was published.");
        }
        while (pageToken is not null);

        return new GmailPimReadResult<CalendarEvent>(
            events,
            nextSyncToken,
            !string.IsNullOrWhiteSpace(nextSyncToken) ? "google-calendar-nextSyncToken" : null,
            IsComplete: true,
            DeletedProviderIds: deletedProviderIds);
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
        if (options.MaxContacts is < 1 or > PimMaximumContacts ||
            options.ContactsSyncToken?.Length > PimMaximumTokenCharacters)
            throw new InvalidDataException("Google People sync options exceed the admitted traversal scope.");

        var contacts = new List<Contact>(Math.Min(options.MaxContacts, 256));
        var deletedProviderIds = new List<string>();
        var seenPageTokens = new HashSet<string>(StringComparer.Ordinal);
        var seenResourceIds = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        string? nextSyncToken = null;
        var usesSyncToken = !string.IsNullOrWhiteSpace(options.ContactsSyncToken);
        var requested = Math.Min(options.MaxContacts, PimMaximumPageSize);
        var pages = 0;
        var providerRecords = 0;
        var totalBytes = 0;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++pages > PimMaximumPages)
                throw new InvalidDataException("Google People traversal exceeded its page limit; no partial inventory was published.");
            var queryParts = new List<string>
            {
                $"pageSize={requested.ToString(CultureInfo.InvariantCulture)}",
                "requestSyncToken=true",
                "personFields=names,emailAddresses,organizations,biographies,metadata,photos"
            };
            if (usesSyncToken)
                queryParts.Add($"syncToken={Uri.EscapeDataString(options.ContactsSyncToken!)}");
            if (pageToken is not null)
                queryParts.Add($"pageToken={Uri.EscapeDataString(pageToken)}");

            var (response, pageBytes) = await SendJsonWithBytesAsync<GooglePeopleConnectionsResponse>(
                PeopleRequest(HttpMethod.Get, $"people/me/connections?{string.Join('&', queryParts)}", accessToken),
                cancellationToken, expiredSyncTokenResource: usesSyncToken ? GmailPimSyncResource.Contacts : null,
                permissionResource: GmailPimSyncResource.Contacts);
            if (totalBytes > PimMaximumTotalBytes - pageBytes)
                throw new InvalidDataException("Google People traversal exceeded its aggregate response limit.");
            totalBytes += pageBytes;
            var rows = response.Connections ?? [];
            if (rows.Count > requested || providerRecords > PimMaximumProviderRecords - rows.Count)
                throw new InvalidDataException("Google People returned more records than the admitted page scope.");
            providerRecords += rows.Count;
            foreach (var person in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (person is null || string.IsNullOrWhiteSpace(person.ResourceName) ||
                    person.ResourceName.Length > PimMaximumTokenCharacters ||
                    !seenResourceIds.Add(person.ResourceName))
                    throw new InvalidDataException("Google People returned a missing or repeated contact identity.");
                if (person.Metadata?.Deleted == true)
                    deletedProviderIds.Add(person.ResourceName);
                else
                {
                    var contact = ToContact(person);
                    if (contact.EmailAddresses.Count > 0 || !string.IsNullOrWhiteSpace(contact.DisplayName))
                    {
                        if (contacts.Count >= options.MaxContacts)
                            throw new InvalidDataException("Google People exceeds the admitted contact scope; no partial inventory was published.");
                        contacts.Add(contact);
                    }
                }
            }
            pageToken = AdmitPimContinuation(response.NextPageToken, seenPageTokens);
            nextSyncToken = AdmitPimSyncToken(response.NextSyncToken);
            if (pageToken is not null && contacts.Count >= options.MaxContacts)
                throw new InvalidDataException("Google People has more pages than the admitted item scope; no partial inventory was published.");
        }
        while (pageToken is not null);

        return new GmailPimReadResult<Contact>(
            contacts,
            nextSyncToken,
            !string.IsNullOrWhiteSpace(nextSyncToken) ? "google-people-nextSyncToken" : null,
            IsComplete: true,
            DeletedProviderIds: deletedProviderIds);
    }

    private static string? AdmitPimContinuation(string? token, HashSet<string> seen)
    {
        if (token is null) return null;
        if (string.IsNullOrWhiteSpace(token) || token.Length > PimMaximumTokenCharacters ||
            !seen.Add(token))
            throw new InvalidDataException("Google returned an oversized or repeated continuation token.");
        return token;
    }

    private static string? AdmitPimSyncToken(string? token)
    {
        if (token is not null && (string.IsNullOrWhiteSpace(token) ||
            token.Length > PimMaximumTokenCharacters))
            throw new InvalidDataException("Google returned an empty or oversized sync token.");
        return token;
    }

    public async Task<IReadOnlyList<Contact>> ListCompleteContactsForImportAsync(
        GmailAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken) =>
        await ListCompleteContactsForImportAsync(settings, accessToken, null, cancellationToken);

    public async Task<IReadOnlyList<Contact>> ListCompleteContactsForImportAsync(
        GmailAccountSettings settings,
        string accessToken,
        IProgress<GmailContactImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            return await ReadCompleteContactsForImportCoreAsync(accessToken, progress, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The bounded Google contact read timed out; no contacts were published.");
        }
    }

    private async Task<IReadOnlyList<Contact>> ReadCompleteContactsForImportCoreAsync(
        string accessToken,
        IProgress<GmailContactImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        var contacts = new List<Contact>();
        var seenResources = new HashSet<string>(StringComparer.Ordinal);
        var seenPageTokens = new HashSet<string>(StringComparer.Ordinal);
        var totalPageBytes = 0;
        string? pageToken = null;
        for (var page = 0; page < ContactImportMaximumPages; page++)
        {
            var query = $"pageSize={ContactImportPageSize.ToString(CultureInfo.InvariantCulture)}&personFields=names,emailAddresses,organizations,biographies,metadata,photos";
            if (pageToken is not null)
                query += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            using var request = PeopleRequest(HttpMethod.Get, $"people/me/connections?{query}", accessToken);
            var (response, pageBytes) = await ReadBoundedContactImportPageAsync(
                request, ContactImportMaximumTotalBytes - totalPageBytes, cancellationToken);
            totalPageBytes += pageBytes;
            if (response.TotalItems is < 0 or > ContactImportPageSize * ContactImportMaximumPages)
                throw new InvalidOperationException("Google reported a contact inventory outside the import limit.");
            var people = response.Connections;
            if (people is null)
            {
                if (contacts.Count != 0 || response.TotalItems != 0 ||
                    response.NextPageToken is not null)
                    throw new InvalidOperationException(
                        "Google did not return a verifiable empty contact list; no contacts were published.");
                people = [];
            }
            if (people.Count > ContactImportPageSize)
                throw new InvalidOperationException("Google returned more contacts than the requested page size; contact import was held.");
            foreach (var person in people)
            {
                if (person.Metadata?.Deleted == true ||
                    !ContactProviderPrincipalWitness.IsGooglePeopleResourceName(person.ResourceName) ||
                    !seenResources.Add(person.ResourceName!))
                    throw new InvalidOperationException("Google returned a deleted, malformed, or repeated contact in a full import; no contacts were published.");
                contacts.Add(ToContact(person));
            }
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new GmailContactImportProgress(
                GmailContactImportPhase.Reading, page + 1, contacts.Count));
            if (response.NextPageToken is null)
            {
                if (response.TotalItems is { } totalItems && totalItems != contacts.Count)
                    throw new InvalidOperationException(
                        "Google's reported contact count did not match the completed page traversal.");
                cancellationToken.ThrowIfCancellationRequested();
                return contacts;
            }
            if (response.NextPageToken.Length is 0 or > 4096 ||
                !seenPageTokens.Add(response.NextPageToken))
                throw new InvalidOperationException("Google contact pagination did not advance; no contacts were published.");
            pageToken = response.NextPageToken;
        }

        throw new InvalidOperationException("Google contacts exceed the complete import limit; no contacts were published.");
    }

    private async Task<(GooglePeopleConnectionsResponse Page, int BytesRead)> ReadBoundedContactImportPageAsync(
        HttpRequestMessage request,
        int remainingTotalBytes,
        CancellationToken cancellationToken)
    {
        // The product-owned identity client disables redirects. A caller-injected
        // identity transport is opaque; the response check below cannot undo a
        // request that its handler already redirected or rewrote.
        hostAccessAdmission?.Invoke(cancellationToken);
        using var response = await identityHttpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!string.Equals(response.RequestMessage?.RequestUri?.AbsoluteUri,
                request.RequestUri?.AbsoluteUri, StringComparison.Ordinal))
            throw new InvalidOperationException("Google contact pagination changed its request endpoint.");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new ProviderAuthenticationRejectedException("gmail", "Gmail");
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentRange is not null ||
            response.Content.Headers.ContentEncoding.Count != 0)
            throw new InvalidOperationException("Google did not return one uncompressed complete contact page.");
        var pageLimit = Math.Min(ContactImportMaximumPageBytes, remainingTotalBytes);
        if (pageLimit <= 0 || response.Content.Headers.ContentLength > pageLimit)
            throw new InvalidOperationException("A Google contact page exceeds the import response limit.");
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var page = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0) break;
                if (page.Length + read > pageLimit)
                    throw new InvalidOperationException("A Google contact page exceeds the import response limit.");
                await page.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            if (response.Content.Headers.ContentLength is { } declaredLength &&
                page.Length != declaredLength)
                throw new InvalidOperationException("Google contact page length changed during the bounded read.");
            page.Position = 0;
            var parsed = await JsonSerializer.DeserializeAsync(page,
                JsonTypeInfo<GooglePeopleConnectionsResponse>(), cancellationToken)
                ?? throw new InvalidOperationException("Google returned an empty contact page.");
            return (parsed, checked((int)page.Length));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
            if (page.TryGetBuffer(out var bytes))
                CryptographicOperations.ZeroMemory(bytes.AsSpan());
        }
    }

    public Task<string?> UpsertCalendarEventAsync(
        GmailAccountSettings settings,
        string accessToken,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken) =>
        Task.FromException<string?>(new NotSupportedException(
            "Google calendar changes are paused until this account can safely confirm them. The event was not sent to Google."));

    public Task DeleteCalendarEventAsync(
        GmailAccountSettings settings,
        string accessToken,
        string eventId,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Google calendar changes are paused until this account can safely confirm them. The deletion was not sent to Google."));

    public Task<string?> UpsertContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken) =>
        Task.FromException<string?>(new GmailContactPreDispatchHoldException());

    async Task<string?> IGmailAdmittedContactWriteClient.UpsertAdmittedContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailAdmittedContactWrite admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        await admission.RequireCurrentCustodyAsync(settings, cancellationToken);
        var contact = admission.Contact;
        if (settings.GooglePrincipal?.IsValid != true || settings.AccountIncarnationId is null ||
            !Guid.TryParseExact(settings.WriterGeneration, "N", out _) ||
            !Guid.TryParseExact(settings.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty || settings.AccountIncarnationId != incarnation.ToString("N"))
            throw new InvalidOperationException("The Gmail contact write has no admitted account principal.");
        if (string.IsNullOrWhiteSpace(settings.AccountId) ||
            contact.SourceAccountId is { } sourceAccountId &&
            !string.Equals(sourceAccountId, settings.AccountId, StringComparison.Ordinal))
            throw new GmailContactPreDispatchHoldException();
        if (!string.IsNullOrWhiteSpace(contact.ExternalUid) &&
            (contact.ProviderPrincipalWitness is not { } witness || !witness.IsValidFor(contact) ||
             witness.AccountIncarnationId != settings.AccountIncarnationId ||
             witness.Issuer != settings.GooglePrincipal.Issuer ||
             witness.Subject != settings.GooglePrincipal.Subject))
            throw new InvalidOperationException("The Gmail contact resource has no matching Google subject witness.");
        var mailbox = await ObserveCurrentMailboxIdentityAsync(accessToken, cancellationToken);
        var subject = await ObserveGoogleSubjectAsync(accessToken, cancellationToken);
        if (mailbox.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            mailbox.Issue != GmailMailboxIdentityObservationIssue.None ||
            subject.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            subject.Issue != GmailMailboxIdentityObservationIssue.None ||
            !string.Equals(mailbox.EmailAddress, settings.EmailAddress, StringComparison.Ordinal) ||
            !string.Equals(subject.Subject, settings.GooglePrincipal.Subject, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected token does not match this Gmail contact account.");

        if (string.IsNullOrWhiteSpace(contact.ExternalUid))
        {
            await admission.RequireCurrentCustodyAsync(settings, cancellationToken);
            var createRequest = PeopleRequest(
                HttpMethod.Post,
                $"./people:createContact?personFields={ContactPersonFields}",
                accessToken,
                ToGooglePersonRequest(contact, null));
            admission.MarkProviderWriteStarted();
            var created = await SendJsonAsync<GooglePersonDto>(createRequest, cancellationToken);
            if (!ContactProviderPrincipalWitness.IsGooglePeopleResourceName(created.ResourceName))
                throw new GmailContactAcknowledgementHoldException();
            return created.ResourceName;
        }

        var resourceName = contact.ExternalUid!;
        var latest = await SendJsonAsync<GooglePersonDto>(
            PeopleRequest(
                HttpMethod.Get,
                $"{resourceName}?personFields={ContactPersonFields}",
                accessToken),
            cancellationToken);
        if (!ContactProviderPrincipalWitness.IsGooglePeopleResourceName(latest.ResourceName) ||
            !string.Equals(latest.ResourceName, resourceName, StringComparison.Ordinal))
            throw new InvalidOperationException("Google returned a different contact resource before update; no PATCH was sent.");
        await admission.RequireCurrentCustodyAsync(settings, cancellationToken);
        var updateRequest = PeopleRequest(
            HttpMethod.Patch,
            $"{resourceName}:updateContact?updatePersonFields={ContactUpdatePersonFields}&personFields={ContactPersonFields}",
            accessToken,
            ToGooglePersonRequest(contact, latest.Metadata));
        admission.MarkProviderWriteStarted();
        var updated = await SendJsonAsync<GooglePersonDto>(updateRequest, cancellationToken);
        if (!ContactProviderPrincipalWitness.IsGooglePeopleResourceName(updated.ResourceName) ||
            !string.Equals(updated.ResourceName, resourceName, StringComparison.Ordinal))
            throw new GmailContactAcknowledgementHoldException();
        return updated.ResourceName;
    }

    public Task DeleteContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        string contactId,
        CancellationToken cancellationToken)
        => Task.FromException(new NotSupportedException(
            "Gmail contact deletion requires a principal-bound contact and local acknowledgement contract."));

    public async Task<ContactPhotoDownload> DownloadContactPhotoAsync(
        GmailAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contact.PhotoUri) ||
            !Uri.TryCreate(contact.PhotoUri, UriKind.Absolute, out var photoUri) ||
            !IsTrustedGooglePhotoUri(photoUri))
        {
            throw new InvalidOperationException("No supported secure Google contact photo URL is available for this card.");
        }

        if (httpClient.DefaultRequestHeaders.Contains("Authorization") ||
            photoHttpClient.DefaultRequestHeaders.Contains("Authorization"))
        {
            throw new InvalidOperationException("The contact photo HTTP client must not carry a default authorization header.");
        }

        // People API photo URLs are image CDN links, not authenticated API routes.
        // They still represent provider access on a host where it is unavailable.
        hostAccessAdmission?.Invoke(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, photoUri);
        using var response = await photoHttpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            throw new InvalidOperationException("Google contact photo redirected to an unchecked destination.");
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ProviderAuthenticationRejectedException("gmail", "Gmail");
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            throw new GmailRateLimitException(response.Headers.RetryAfter?.Delta);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Google contact photo returned HTTP {(int)response.StatusCode}.");
        }

        return await ContactPhotoResponseReader.ReadAsync(response, cancellationToken);
    }

    private async Task<GmailMessageDto> ReadMessageDtoAsync(
        string messageId,
        string format,
        string accessToken,
        CancellationToken cancellationToken) =>
        (await ReadMessageDtoWithBytesAsync(messageId, format, accessToken,
            cancellationToken, GmailJsonMaximumPageBytes)).Message;

    private async Task<(GmailMessageDto Message, int Bytes)> ReadMessageDtoWithBytesAsync(
        string messageId,
        string format,
        string accessToken,
        CancellationToken cancellationToken,
        int maximumJsonBytes)
    {
        if (string.IsNullOrWhiteSpace(messageId) || messageId.Length > 4096)
            throw new InvalidDataException("Gmail message identity is outside its admitted scope.");
        var (message, bytes) = await SendJsonWithBytesAsync<GmailMessageDto>(
            Request(
                HttpMethod.Get,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}?format={Uri.EscapeDataString(format)}",
                accessToken),
            cancellationToken, maximumJsonBytes);
        if (!string.Equals(message.Id, messageId, StringComparison.Ordinal))
            throw new InvalidDataException("Gmail returned a different message identity.");
        return (message, bytes);
    }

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

    private Task<HttpResponseMessage> SendAdmittedHeadersAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        hostAccessAdmission?.Invoke(cancellationToken);
        return ObservedHttpResponseAdmission.SendHeadersAsync(
            httpClient, request, cancellationToken);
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
        var requestUri = ProviderBearerRequestUriAdmission.Resolve(requestBaseUri, relativePath);
        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
        {
            if (body is GmailRawMessageRequest or GmailDraftCreateRequest)
            {
                // Raw MIME is base64url ASCII. Serialize it directly to UTF-8 so
                // a second, full-size UTF-16 JSON string is never materialized.
                request.Content = new ByteArrayContent(
                    JsonSerializer.SerializeToUtf8Bytes(body, JsonTypeInfo(body.GetType())));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
                {
                    CharSet = Encoding.UTF8.WebName
                };
            }
            else
            {
                request.Content = new StringContent(
                    JsonSerializer.Serialize(body, JsonTypeInfo(body.GetType())),
                    Encoding.UTF8,
                    "application/json");
            }
        }

        return request;
    }

    private static bool IsTrustedGooglePhotoUri(Uri uri)
    {
        const string photoHostSuffix = ".googleusercontent.com";
        if (uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port != 443 ||
            uri.UserInfo.Length != 0 ||
            uri.HostNameType != UriHostNameType.Dns ||
            !uri.IdnHost.EndsWith(photoHostSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var subdomain = uri.IdnHost[..^photoHostSuffix.Length];
        if (subdomain.Length <= 2 ||
            !subdomain.StartsWith("lh", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var index = 2; index < subdomain.Length; index++)
        {
            if (subdomain[index] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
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
            Start: calendarEvent.Temporal is null ? ToGmailCalendarDateTime(calendarEvent.StartsAt, calendarEvent.TimeZoneId)
                : new GmailCalendarDateTime(calendarEvent.StartsAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), null),
            End: calendarEvent.Temporal is null ? ToGmailCalendarDateTime(calendarEvent.EndsAt, calendarEvent.TimeZoneId)
                : new GmailCalendarDateTime(calendarEvent.EndsAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), null),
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
        if (startsAt == default || endsAt == default)
            throw new InvalidDataException("Gmail calendar returned an event without admitted start and end times.");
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
        if (string.IsNullOrWhiteSpace(value) || value.Length < 10)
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
        CancellationToken cancellationToken,
        int maximumBytes = GmailJsonMaximumPageBytes)
    {
        var (value, _) = await SendJsonWithBytesAsync<T>(request, cancellationToken, maximumBytes);
        return value;
    }

    private async Task<(T Value, int Bytes)> SendJsonWithBytesAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        int maximumBytes = GmailJsonMaximumPageBytes,
        GmailPimSyncResource? expiredSyncTokenResource = null,
        GmailPimSyncResource? permissionResource = null)
    {
        using (request)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(GmailJsonResponseDeadline);
            try
            {
                using var response = await SendAdmittedHeadersAsync(request, deadline.Token);
                if (expiredSyncTokenResource == GmailPimSyncResource.Calendar &&
                    response.StatusCode == HttpStatusCode.Gone)
                    throw new GmailPimExpiredSyncTokenException(GmailPimSyncResource.Calendar);
                if (expiredSyncTokenResource == GmailPimSyncResource.Contacts &&
                    await HasExpiredPeopleSyncTokenErrorInfoAsync(response, deadline.Token))
                    throw new GmailPimExpiredSyncTokenException(GmailPimSyncResource.Contacts);
                if (permissionResource is { } resource && response.StatusCode == HttpStatusCode.Forbidden)
                    throw new GmailPimPermissionRejectedException(resource);
                await EnsureSuccessAsync(response, deadline.Token);
                return await ReadJsonResponseAsync<T>(
                    response, request.Method, maximumBytes, deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Gmail JSON response timed out or was canceled without caller cancellation.");
            }
        }
    }

    private static async Task<bool> HasExpiredPeopleSyncTokenErrorInfoAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // People documents a machine-readable ErrorInfo reason, not a status-only
        // expiration signal. Never classify a generic 410 or expose the error body.
        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Gone) ||
            response.Content.Headers.ContentLength is < 1 or > PimMaximumErrorInfoBytes ||
            response.Content.Headers.ContentRange is not null ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType,
                "application/json", StringComparison.OrdinalIgnoreCase) ||
            response.Content.Headers.ContentEncoding.Any(value =>
                !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
            return false;

        var bytes = new byte[PimMaximumErrorInfoBytes + 1];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var length = 0;
            while (length < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken);
                if (read == 0) break;
                length += read;
            }
            if (length == 0 || length > PimMaximumErrorInfoBytes ||
                response.Content.Headers.ContentLength is long declared && declared != length)
                return false;

            try
            {
                using var document = JsonDocument.Parse(bytes.AsMemory(0, length),
                    new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("error", out var error) ||
                    error.ValueKind != JsonValueKind.Object ||
                    !error.TryGetProperty("code", out var code) ||
                    code.ValueKind != JsonValueKind.Number ||
                    !code.TryGetInt32(out var statusCode) || statusCode != (int)response.StatusCode ||
                    !error.TryGetProperty("details", out var details) ||
                    details.ValueKind != JsonValueKind.Array || details.GetArrayLength() > 16)
                    return false;
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind == JsonValueKind.Object &&
                        detail.TryGetProperty("@type", out var type) &&
                        type.ValueKind == JsonValueKind.String &&
                        string.Equals(type.GetString(), "type.googleapis.com/google.rpc.ErrorInfo", StringComparison.Ordinal) &&
                        detail.TryGetProperty("reason", out var reason) &&
                        reason.ValueKind == JsonValueKind.String &&
                        string.Equals(reason.GetString(), "EXPIRED_SYNC_TOKEN", StringComparison.Ordinal))
                        return true;
                }
            }
            catch (JsonException)
            {
                return false;
            }
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static async Task<(T Value, int Bytes)> ReadJsonResponseAsync<T>(
        HttpResponseMessage response,
        HttpMethod method,
        int maximumBytes,
        CancellationToken cancellationToken,
        Action<ReadOnlyMemory<byte>>? admitBeforeModel=null)
    {
        if (maximumBytes is < 1 or > GmailJsonMaximumPageBytes ||
            (method.Equals(HttpMethod.Get)
                ? response.StatusCode != HttpStatusCode.OK
                : response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)) ||
            response.Content.Headers.ContentRange is not null ||
            response.Content.Headers.ContentLength is < 0 ||
            response.Content.Headers.ContentLength > maximumBytes ||
            response.Content.Headers.ContentEncoding.Any(value =>
                !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Gmail JSON response is partial, unsupported or exceeds its admitted scope.");

        var bytes = new byte[maximumBytes + 1];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var length = 0;
            while (length < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0) break;
                length += read;
            }
            if (length > maximumBytes ||
                response.Content.Headers.ContentLength is long declared && declared != length)
                throw new InvalidDataException("Gmail JSON response exceeded its byte limit or declared length.");
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                admitBeforeModel?.Invoke(bytes.AsMemory(0,length));
                var value = JsonSerializer.Deserialize(bytes.AsSpan(0, length), JsonTypeInfo<T>()) ??
                    throw new InvalidDataException("Gmail returned an empty JSON response.");
                return (value, length);
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Gmail returned invalid JSON for this route.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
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
        using (request)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(GmailJsonResponseDeadline);
            try
            {
                using var response = await SendAdmittedHeadersAsync(request, deadline.Token);
                await EnsureSuccessAsync(response, deadline.Token, messageRequired);
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent) ||
                    response.Content.Headers.ContentRange is not null)
                    throw new InvalidDataException("Gmail returned an unsupported mutation acknowledgement status.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Gmail mutation acknowledgement timed out or was canceled without caller cancellation.");
            }
        }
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

        // Provider error bodies and ReasonPhrase can contain private mail or
        // HTML. Numeric status and Retry-After are enough to classify failure.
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
            throw new GmailRateLimitException(response.Headers.RetryAfter?.Delta);
        }

        throw new InvalidOperationException($"Gmail API returned HTTP {(int)response.StatusCode}. Review the account and retry.");
    }

    private static GmailMessageSummary ToSummary(
        GmailMessageDto message, GmailAccountSettings settings, string requestedMessageId)
    {
        var headers = HeaderMap(message.Payload);
        var summary = new GmailMessageSummary(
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
        // Keep the existing public record and its value equality unchanged. A
        // public with-copy gets a new object and cannot carry this observation.
        GmailCategoryMetadataObservations.Attach(summary,
            GmailCategoryMetadataObservation.Capture(
                settings, requestedMessageId, message.Id, message.HistoryId, message.LabelIds));
        return summary;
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

    internal Func<string>? MimeBoundaryCandidateFactoryForTests { get; init; }

    private static string ToRawMime(
        GmailDraftRequest request,
        CancellationToken cancellationToken,
        Func<string>? boundaryCandidateFactory = null)
    {
        var admitted = GmailMimeHeaderAdmission.Capture(request, cancellationToken);
        GmailMimeSizeAdmission.Validate(admitted, cancellationToken);
        using var attachmentBytes = GmailMimeAttachmentBytes.Capture(admitted.Attachments, cancellationToken);
        var builder = new StringBuilder();
        AppendMimeLine(builder, GmailMimeMailboxAdmission.FormatFrom(admitted.From, cancellationToken));
        if (admitted.To.Count > 0)
            AppendMimeLine(builder, GmailMimeMailboxAdmission.FormatRecipients("To", admitted.To, cancellationToken));
        if (admitted.Cc.Count > 0)
        {
            AppendMimeLine(builder, GmailMimeMailboxAdmission.FormatRecipients("Cc", admitted.Cc, cancellationToken));
        }

        // Gmail's raw API uses Bcc headers to select recipients. Until its
        // delivered-recipient views are verified, never serialize a Bcc list
        // or silently omit those recipients from a send or draft.
        if (admitted.Bcc.Count > 0)
            throw GmailMimeHeaderAdmission.BccPrivacyHold();

        AppendMimeLine(builder, $"Subject: {GmailMimeHeaderAdmission.EncodeSubject(admitted.Subject, cancellationToken)}");
        if (!string.IsNullOrWhiteSpace(admitted.ClientOperationId))
        {
            AppendMimeLine(builder, $"Message-ID: <{ProviderOperationIdentity.ToMessageId(admitted.ClientOperationId)}>");
            AppendMimeLine(builder, $"{ProviderOperationIdentity.HeaderName}: {admitted.ClientOperationId}");
        }

        AppendMimeLine(builder, "MIME-Version: 1.0");

        var hasHtmlAlternative = !string.IsNullOrWhiteSpace(admitted.HtmlBody);
        if (admitted.Attachments.Count == 0)
        {
            if (hasHtmlAlternative)
            {
                var alternativeBoundary = GmailMimeBoundaryAdmission.Choose(
                    admitted, cancellationToken, candidateFactory: boundaryCandidateFactory);
                AppendMimeLine(builder, $"Content-Type: multipart/alternative; boundary=\"{alternativeBoundary}\"");
                AppendMimeLine(builder);
                AppendMimeAlternative(builder, admitted, alternativeBoundary, cancellationToken);
            }
            else
            {
                AppendMimeLine(builder, "Content-Type: text/plain; charset=utf-8");
                AppendMimeLine(builder, "Content-Transfer-Encoding: base64");
                AppendMimeLine(builder);
                AppendMimeBase64Text(builder, admitted.PlainTextBody, cancellationToken, includeTerminalLineBreak: true);
            }
            return EncodeRawMime(builder, cancellationToken);
        }

        var boundary = GmailMimeBoundaryAdmission.Choose(
            admitted, cancellationToken, candidateFactory: boundaryCandidateFactory);
        AppendMimeLine(builder, $"Content-Type: multipart/mixed; boundary=\"{boundary}\"");
        AppendMimeLine(builder);
        AppendMimeLine(builder, $"--{boundary}");
        if (hasHtmlAlternative)
        {
            var alternativeBoundary = GmailMimeBoundaryAdmission.Choose(
                admitted, cancellationToken, boundary, boundaryCandidateFactory);
            AppendMimeLine(builder, $"Content-Type: multipart/alternative; boundary=\"{alternativeBoundary}\"");
            AppendMimeLine(builder);
            AppendMimeAlternative(builder, admitted, alternativeBoundary, cancellationToken);
        }
        else
        {
            AppendMimeLine(builder, "Content-Type: text/plain; charset=utf-8");
            AppendMimeLine(builder, "Content-Transfer-Encoding: base64");
            AppendMimeLine(builder);
            AppendMimeBase64Text(builder, admitted.PlainTextBody, cancellationToken);
        }

        for (var index = 0; index < admitted.Attachments.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attachment = admitted.Attachments[index];
            var attachmentHeaders = GmailMimeAttachmentFileNameAdmission.Format(
                attachment.ContentType, attachment.FileName, cancellationToken);
            AppendMimeLine(builder, $"--{boundary}");
            AppendMimeLine(builder, attachmentHeaders.ContentType);
            AppendMimeLine(builder, "Content-Transfer-Encoding: base64");
            AppendMimeLine(builder, attachmentHeaders.ContentDisposition);
            AppendMimeLine(builder);
            AppendMimeBase64(builder, attachmentBytes[index], cancellationToken);
        }

        AppendMimeLine(builder, $"--{boundary}--");
        return EncodeRawMime(builder, cancellationToken);
    }

    private static void AppendMimeAlternative(StringBuilder builder, GmailDraftRequest request,
        string boundary, CancellationToken cancellationToken)
    {
        AppendMimeLine(builder, $"--{boundary}");
        AppendMimeLine(builder, "Content-Type: text/plain; charset=utf-8");
        AppendMimeLine(builder, "Content-Transfer-Encoding: base64");
        AppendMimeLine(builder);
        AppendMimeBase64Text(builder, request.PlainTextBody, cancellationToken);

        AppendMimeLine(builder, $"--{boundary}");
        AppendMimeLine(builder, "Content-Type: text/html; charset=utf-8");
        AppendMimeLine(builder, "Content-Transfer-Encoding: base64");
        AppendMimeLine(builder);
        AppendMimeBase64Text(builder, request.HtmlBody!, cancellationToken);
        AppendMimeLine(builder, $"--{boundary}--");
    }

    // The direct HTTP entry points receive caller-owned byte arrays. Keep a
    // bounded private copy until raw MIME has been built, then clear it. The
    // caller must not mutate an array while its individual copy is in progress.
    private sealed class GmailMimeAttachmentBytes : IDisposable
    {
        private readonly byte[][] owned;

        private GmailMimeAttachmentBytes(byte[][] owned) => this.owned = owned;

        public byte[] this[int index] => owned[index];

        public static GmailMimeAttachmentBytes Capture(
            IReadOnlyList<GmailAttachment> attachments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attachments.Count > DraftRequestCapture.MaximumAttachments)
                throw Limit();

            var sources = new byte[attachments.Count][];
            var aggregate = 0;
            for (var index = 0; index < sources.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = attachments[index].Content;
                if (source is null ||
                    source.Length > DraftRequestCapture.MaximumAttachmentBytes ||
                    source.Length > DraftRequestCapture.MaximumAggregateAttachmentBytes - aggregate)
                    throw Limit();
                aggregate += source.Length;
                sources[index] = source;
            }

            var owned = new byte[sources.Length][];
            var transferred = false;
            try
            {
                for (var index = 0; index < sources.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var copy = new byte[sources[index].Length];
                    owned[index] = copy;
                    sources[index].AsSpan().CopyTo(copy);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                var captured = new GmailMimeAttachmentBytes(owned);
                transferred = true;
                return captured;
            }
            finally
            {
                if (!transferred)
                    foreach (var bytes in owned)
                        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }

        public void Dispose()
        {
            foreach (var bytes in owned) CryptographicOperations.ZeroMemory(bytes);
        }

        private static InvalidOperationException Limit() =>
            new("Gmail attachment content exceeds the local payload limits. No Gmail send or draft request was created.");
    }

    private static void AppendMimeLine(StringBuilder builder, string? value = null)
    {
        RequireMimeCapacity(builder, (value?.Length ?? 0) + 2);
        if (value is not null)
        {
            GmailMimeHeaderAdmission.ValidatePhysicalLine(value);
            builder.Append(value);
        }
        builder.Append("\r\n");
    }

    // RFC 2045 applies transfer encoding to each leaf after canonicalizing
    // text line breaks to CRLF. Each base64 line uses 57-byte and 76-character
    // work buffers; the bounded MIME builder and base64url string are still
    // materialized separately.
    private static void AppendMimeBase64Text(StringBuilder builder, string body,
        CancellationToken cancellationToken, bool includeTerminalLineBreak = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lineBytes = new byte[57];
        var lineChars = new char[76];
        var lineLength = 0;
        try
        {
            void FlushLine()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Convert.TryToBase64Chars(lineBytes.AsSpan(0, lineLength), lineChars, out var written))
                    throw new InvalidOperationException("Gmail could not encode the selected MIME body. No Gmail send or draft request was created.");
                RequireMimeCapacity(builder, written + 2);
                builder.Append(lineChars, 0, written).Append("\r\n");
                lineLength = 0;
            }

            void AppendByte(byte value)
            {
                lineBytes[lineLength++] = value;
                if (lineLength == lineBytes.Length) FlushLine();
            }

            Span<byte> runeBytes = stackalloc byte[4];
            for (var index = 0; index < body.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var character = body[index];
                if (character is '\r' or '\n')
                {
                    if (character == '\r' && index + 1 < body.Length && body[index + 1] == '\n') index++;
                    AppendByte((byte)'\r');
                    AppendByte((byte)'\n');
                    continue;
                }

                if (!Rune.TryGetRuneAt(body, index, out var rune))
                    throw new InvalidOperationException("Gmail cannot encode the selected MIME body. No Gmail send or draft request was created.");
                var written = rune.EncodeToUtf8(runeBytes);
                for (var byteIndex = 0; byteIndex < written; byteIndex++)
                    AppendByte(runeBytes[byteIndex]);
                index += rune.Utf16SequenceLength - 1;
            }

            // The former single-part writer's trailing CRLF was body data.
            // In multipart, the base64 line terminator supplies the framing
            // CRLF before the next delimiter and is not encoded body data.
            if (includeTerminalLineBreak)
            {
                AppendByte((byte)'\r');
                AppendByte((byte)'\n');
            }
            if (lineLength > 0) FlushLine();
            else if (body.Length == 0 && !includeTerminalLineBreak) AppendMimeLine(builder);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(lineBytes);
            Array.Clear(lineChars);
        }
    }

    private static void AppendMimeBase64(StringBuilder builder, byte[] content,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.Length == 0)
        {
            AppendMimeLine(builder);
            return;
        }

        var lineChars = new char[76];
        try
        {
            for (var offset = 0; offset < content.Length; offset += 57)
            {
                if ((offset & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(57, content.Length - offset);
                if (!Convert.TryToBase64Chars(content.AsSpan(offset, count), lineChars, out var written))
                    throw new InvalidOperationException("Gmail could not encode the selected MIME attachment. No Gmail send or draft request was created.");
                RequireMimeCapacity(builder, written + 2);
                builder.Append(lineChars, 0, written).Append("\r\n");
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            Array.Clear(lineChars);
        }
    }

    private static string EncodeRawMime(StringBuilder builder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (builder.Length > GmailMimeSizeAdmission.MaximumBytes) throw GmailMimeSizeAdmission.Limit();
        // Header admission and leaf base64 emit only 7-bit ASCII. Check the
        // completed builder before allocating the base64url string so one char
        // is exactly one byte even if a future writer adds a different MIME field.
        foreach (var chunk in builder.GetChunks())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var character in chunk.Span)
                if (character > 127)
                    throw new InvalidOperationException("Gmail MIME contains a non-ASCII wire character. No Gmail send or draft request was created.");
        }
        return Base64Url(builder, cancellationToken);
    }

    private static string Base64Url(StringBuilder builder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var remainder = builder.Length % 3;
        var outputCharacters = checked(builder.Length / 3 * 4 + (remainder == 0 ? 0 : remainder + 1));
        return string.Create(outputCharacters, (Builder: builder, Token: cancellationToken),
            static (output, state) =>
            {
                // A multiple of three keeps base64 groups stable across
                // StringBuilder chunks without allocating the entire MIME byte array.
                const int ChunkBytes = 3 * 1024;
                Span<byte> buffer = stackalloc byte[ChunkBytes];
                var buffered = 0;
                var outputOffset = 0;

                static void WriteTriples(ReadOnlySpan<byte> source, Span<char> target, ref int offset)
                {
                    var expected = source.Length / 3 * 4;
                    if (expected > target.Length - offset ||
                        !Convert.TryToBase64Chars(source, target.Slice(offset, expected), out var written) ||
                        written != expected)
                        throw new InvalidOperationException("Gmail could not encode the selected MIME message. No Gmail send or draft request was created.");
                    offset += written;
                }

                try
                {
                    foreach (var chunk in state.Builder.GetChunks())
                    {
                        var remaining = chunk.Span;
                        while (!remaining.IsEmpty)
                        {
                            state.Token.ThrowIfCancellationRequested();
                            var count = Math.Min(remaining.Length, buffer.Length - buffered);
                            var written = Encoding.ASCII.GetBytes(remaining[..count], buffer[buffered..]);
                            if (written != count)
                                throw new InvalidOperationException("Gmail MIME changed during serialization. No Gmail send or draft request was created.");
                            buffered += written;
                            remaining = remaining[count..];
                            if (buffered == buffer.Length)
                            {
                                WriteTriples(buffer, output, ref outputOffset);
                                buffered = 0;
                            }
                        }
                    }

                    var complete = buffered / 3 * 3;
                    if (complete > 0)
                        WriteTriples(buffer[..complete], output, ref outputOffset);
                    var tailLength = buffered - complete;
                    if (tailLength > 0)
                    {
                        Span<char> tail = stackalloc char[4];
                        try
                        {
                            if (!Convert.TryToBase64Chars(buffer.Slice(complete, tailLength), tail, out var written) || written != 4)
                                throw new InvalidOperationException("Gmail could not encode the selected MIME message. No Gmail send or draft request was created.");
                            if (tailLength + 1 > output.Length - outputOffset)
                                throw new InvalidOperationException("Gmail MIME encoding length changed. No Gmail send or draft request was created.");
                            tail.Slice(0, tailLength + 1).CopyTo(output.Slice(outputOffset));
                            outputOffset += tailLength + 1;
                        }
                        finally { tail.Clear(); }
                    }

                    if (outputOffset != output.Length)
                        throw new InvalidOperationException("Gmail MIME encoding length changed. No Gmail send or draft request was created.");
                    for (var index = 0; index < output.Length; index++)
                    {
                        if ((index & 4095) == 0) state.Token.ThrowIfCancellationRequested();
                        if (output[index] == '+') output[index] = '-';
                        else if (output[index] == '/') output[index] = '_';
                    }
                    state.Token.ThrowIfCancellationRequested();
                }
                finally
                {
                    buffer.Clear();
                }
            });
    }

    private static void RequireMimeCapacity(StringBuilder builder, int addedCharacters)
    {
        if (addedCharacters < 0 || builder.Length > GmailMimeSizeAdmission.MaximumBytes - addedCharacters)
            throw GmailMimeSizeAdmission.Limit();
    }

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
        GmailPartDto? Payload,
        string? HistoryId = null);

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
        string? NextSyncToken,
        int? TotalItems);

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
    [JsonSerializable(typeof(GmailVacationSettingsDto))]
    private sealed partial class GmailHttpJsonSerializerContext : JsonSerializerContext;
}


// Captures the exact printable header metadata later written into raw MIME.
// Body text and attachment bytes are not header metadata; attachment-byte
// ownership remains the separate queued-payload admission task.
internal static class GmailMimeHeaderAdmission
{
    private const int SubjectHeaderPrefixLength = 9;
    private const int MaximumPhysicalHeaderCharacters = 998;

    public static GmailDraftRequest Capture(GmailDraftRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var from = Header(request.From, "From", DraftRequestCapture.MaximumReferenceCharacters,
            cancellationToken, allowUnicode: true);
        _ = GmailMimeMailboxAdmission.FormatFrom(from, cancellationToken);
        var subject = Header(request.Subject, "Subject", DraftRequestCapture.MaximumOrdinaryCharacters, cancellationToken, allowUnicode: true);
        // New queue entries must pass the same deterministic Subject encoder
        // that replay and direct HTTP use at the final wire boundary.
        _ = EncodeSubject(subject, cancellationToken);
        var identity = request.ClientOperationId is null
            ? null
            : Header(request.ClientOperationId, "operation identity",
                DraftRequestCapture.MaximumOrdinaryCharacters, cancellationToken);
        if (!string.IsNullOrWhiteSpace(identity))
        {
            string messageId;
            try { messageId = ProviderOperationIdentity.ToMessageId(identity); }
            catch (ArgumentException) { throw Unsupported("operation identity"); }
            RequireLength("Message-ID", "Message-ID: <".Length + (long)messageId.Length + 1);
            RequireLength("operation identity",
                ProviderOperationIdentity.HeaderName.Length + 2L + identity.Length);
        }

        var recipients = 0;
        var to = Addresses(request.To, "To", ref recipients, cancellationToken);
        if (to.Length > 0)
            _ = GmailMimeMailboxAdmission.FormatRecipients("To", to, cancellationToken);
        var cc = Addresses(request.Cc, "Cc", ref recipients, cancellationToken);
        if (cc.Length > 0)
            _ = GmailMimeMailboxAdmission.FormatRecipients("Cc", cc, cancellationToken);
        var bcc = Addresses(request.Bcc, "Bcc", ref recipients, cancellationToken);
        if (bcc.Length > 0) throw BccPrivacyHold();
        if (request.Attachments is null ||
            request.Attachments.Count > DraftRequestCapture.MaximumAttachments)
            throw Unsupported("attachments");
        var attachments = new GmailAttachment[request.Attachments.Count];
        for (var index = 0; index < attachments.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attachment = request.Attachments[index] ?? throw Unsupported("attachment");
            var fileName = Header(attachment.FileName, "attachment filename",
                DraftRequestCapture.MaximumReferenceCharacters, cancellationToken, allowUnicode: true);
            var contentType = Header(attachment.ContentType, "attachment media type",
                DraftRequestCapture.MaximumReferenceCharacters, cancellationToken);
            if (!IsMediaType(contentType) || attachment.Content is null)
                throw Unsupported("attachment media type or content");
            _ = GmailMimeAttachmentFileNameAdmission.Format(contentType, fileName, cancellationToken);
            // Strings are immutable and held in this private array. Content
            // remains borrowed here; direct HTTP MIME construction copies it
            // before encoding, and queued paths serialize captured bytes.
            attachments[index] = new GmailAttachment(attachment.Id, fileName,
                contentType, attachment.Content);
        }
        // Both new queue writes and raw replay must admit every emitted text
        // part before its canonical UTF-8/base64 transfer projection.
        GmailMimeBodyAdmission.ValidateEmittedParts(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return request with
        {
            From = from,
            To = to,
            Cc = cc,
            Bcc = bcc,
            Subject = subject,
            ClientOperationId = identity,
            Attachments = attachments
        };
    }

    // Subject is an unstructured Unicode header; mailbox display names use
    // the separate structured single-mailbox admission and RFC 2047 writer.
    // MIME filename parameters use separate bounded admission.
    public static string EncodeSubject(string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value.All(static character => character <= '~'))
        {
            if (value.Length > DraftRequestCapture.MaximumOrdinaryCharacters)
                throw Unsupported("Subject");
            if (value.Length <= MaximumPhysicalHeaderCharacters - SubjectHeaderPrefixLength)
                return value;

            // Insert CRLF only before an existing SP. Unfolding removes that
            // CRLF and recovers the exact original Subject, including its spaces.
            var folded = new StringBuilder(value.Length);
            var start = 0;
            var firstLine = true;
            while (start < value.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var capacity = MaximumPhysicalHeaderCharacters -
                    (firstLine ? SubjectHeaderPrefixLength : 0);
                if (value.Length - start <= capacity)
                {
                    folded.Append(value, start, value.Length - start);
                    break;
                }

                var lastSpace = -1;
                var lastCandidate = start + capacity;
                for (var index = start + 1; index <= lastCandidate; index++)
                {
                    if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (value[index] == ' ') lastSpace = index;
                }
                if (lastSpace < 0) throw Unsupported("Subject");
                folded.Append(value, start, lastSpace - start);
                folded.Append("\r\n");
                if (folded.Length > DraftRequestCapture.MaximumOrdinaryCharacters)
                    throw Unsupported("Subject");
                start = lastSpace;
                firstLine = false;
            }
            if (folded.Length > DraftRequestCapture.MaximumOrdinaryCharacters)
                throw Unsupported("Subject");
            return folded.ToString();
        }

        var options = FormatOptions.Default.Clone();
        options.International = false;
        options.NewLineFormat = NewLineFormat.Dos;
        // Leave room for the nine-byte "Subject: " prefix on the first line.
        options.MaxLineLength = 66;
        var encoded = Rfc2047.EncodeText(options, Encoding.UTF8, value);
        cancellationToken.ThrowIfCancellationRequested();
        var column = SubjectHeaderPrefixLength;
        for (var index = 0; index < encoded.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var character = encoded[index];
            if (character == '\r')
            {
                if (index + 2 >= encoded.Length || encoded[index + 1] != '\n' ||
                    (encoded[index + 2] != (byte)' ' && encoded[index + 2] != (byte)'\t'))
                    throw Unsupported("Subject");
                column = 0;
                index++;
                continue;
            }
            if ((character < 32 || character > 126) &&
                !(character == (byte)'\t' && column == 0))
                throw Unsupported("Subject");
            if (++column > 76) throw Unsupported("Subject");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Encoding.ASCII.GetString(encoded);
    }

    // The queue-side checks above count exactly the literal strings emitted by
    // ToRawMime. This final check also covers generated constants and the
    // encoded Subject at the actual output boundary.
    public static void ValidatePhysicalLine(string value)
    {
        var column = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '\r')
            {
                if (index + 2 >= value.Length || value[index + 1] != '\n' ||
                    (value[index + 2] != ' ' && value[index + 2] != '\t'))
                    throw Unsupported("MIME header");
                column = 0;
                index++;
                continue;
            }
            if ((character < ' ' || character > '~') &&
                !(character == '\t' && column == 0))
                throw Unsupported("MIME header");
            if (++column > MaximumPhysicalHeaderCharacters)
                throw Unsupported("MIME header");
        }
    }

    private static void RequireLength(string field, long length)
    {
        if (length > MaximumPhysicalHeaderCharacters) throw Unsupported(field);
    }

    public static string EscapeQuotedFileName(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string[] Addresses(IReadOnlyList<string>? values, string field,
        ref int total, CancellationToken cancellationToken)
    {
        if (values is null || values.Count > DraftRequestCapture.MaximumRecipients - total)
            throw Unsupported(field);
        var captured = new string[values.Count];
        for (var index = 0; index < captured.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            captured[index] = Header(values[index], field,
                DraftRequestCapture.MaximumReferenceCharacters, cancellationToken,
                allowUnicode: true);
        }
        total += captured.Length;
        return captured;
    }

    private static string Header(string? value, string field, int maximum,
        CancellationToken cancellationToken, bool allowUnicode = false)
    {
        if (value is null || value.Length > maximum) throw Unsupported(field);
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var character = value[index];
            if (char.IsControl(character) || character > '~' && !allowUnicode)
                throw new InvalidOperationException($"Gmail cannot serialize the {field} header because it contains a control or unsupported non-ASCII character. Review the message before retrying.");
            if (allowUnicode && char.IsHighSurrogate(character))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index]))
                    throw Unsupported(field);
            }
            else if (allowUnicode && char.IsLowSurrogate(character))
                throw Unsupported(field);
        }
        return value;
    }

    private static bool IsMediaType(string value)
    {
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1 || slash != value.LastIndexOf('/'))
            return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (index != slash && !IsMediaToken(value[index])) return false;
        }
        return true;
    }

    private static bool IsMediaToken(char character) =>
        char.IsAsciiLetterOrDigit(character) ||
        character is '!' or '#' or '$' or '%' or '&' or '*' or '+' or '-' or '.' or '^' or '_' or '|' or '~' ||
        character == (char)39 || character == (char)96;

    internal static InvalidOperationException BccPrivacyHold() =>
        new("Gmail Bcc delivery is held until recipient-view privacy is verified. Keep this message for review; Tapal did not submit this attempt.");

    private static InvalidOperationException Unsupported(string field) =>
        new($"Gmail cannot serialize the {field} header safely. Review the message before retrying.");
}
