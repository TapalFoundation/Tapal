using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Calendar;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.Providers.Dav;

public sealed class DavPersonalInformationSyncService
{
    private readonly IDavPersonalInformationClient client;
    private readonly IPersonalInformationService store;
    private readonly ISecretStore secretStore;
    private readonly IcsCalendarService icsCalendarService = new();

    // The HTTP client bounds each response, but a caller can also supply an
    // in-memory client. Admit every returned object and the combined input
    // before any local event or contact is published.
    private const int MaximumObjectCharacters = 8 * 1024 * 1024;
    private const int MaximumAggregateInputCharacters = 24 * 1024 * 1024;
    private const int MaximumCalendarObjects = 500;
    private const int MaximumAddressBookObjects = 1_000;
    private const int MaximumPreparedEvents = 2_000;
    private const int MaximumPreparedContacts = 2_000;
    private static readonly IcsParseLimits CalendarParseLimits = IcsParseLimits.LocalFileDefault with
    {
        MaximumInputCharacters = MaximumObjectCharacters,
        MaximumCalendars = 1,
        MaximumEvents = 256,
        MaximumRetainedCharacters = 16 * 1024 * 1024,
        MaximumWorkUnits = 64L * 1024 * 1024
    };
    private static readonly VCardParseLimits ContactParseLimits = VCardParseLimits.LocalFileDefault with
    {
        MaximumInputCharacters = MaximumObjectCharacters,
        MaximumCards = 16,
        MaximumProjectedCharacters = MaximumObjectCharacters,
        MaximumWorkUnits = 32L * 1024 * 1024
    };

    public DavPersonalInformationSyncService(
        IDavPersonalInformationClient client,
        IPersonalInformationService store,
        ISecretStore secretStore)
    {
        this.client = client;
        this.store = store;
        this.secretStore = secretStore;
    }

    public async Task<DavSyncSummary> SyncAsync(
        DavAccountSettings settings,
        DavSyncOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.MaxCalendarObjects is < 0 or > MaximumCalendarObjects ||
            options.MaxContacts is < 0 or > MaximumAddressBookObjects)
            throw new InvalidDataException("DAV sync object limit is unavailable.");

        var secret = await ReadSecretAsync(settings, cancellationToken);
        IReadOnlyList<DavCalendarObject> calendarObjects = settings.CalendarEndpoint is null
            ? []
            : await client.ListCalendarObjectsAsync(settings, secret, options, cancellationToken);
        IReadOnlyList<DavAddressBookObject> addressBookObjects = settings.ContactsEndpoint is null
            ? []
            : await client.ListAddressBookObjectsAsync(settings, secret, options, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (calendarObjects is null || calendarObjects.Count > options.MaxCalendarObjects ||
            addressBookObjects is null || addressBookObjects.Count > options.MaxContacts)
            throw new InvalidDataException("DAV sync returned too many or unavailable objects.");

        var remainingInputCharacters = MaximumAggregateInputCharacters;
        var events = new List<CalendarEvent>();
        foreach (var item in calendarObjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var raw = AdmitObject(item?.RawIcs, ref remainingInputCharacters);
            var parsed = icsCalendarService.ParseInvites(raw, CalendarParseLimits, cancellationToken);
            if (parsed.Count == 0 || parsed.Count > MaximumPreparedEvents - events.Count ||
                parsed.Any(invite => invite.ProjectionGaps.Count != 0))
                throw new InvalidDataException("DAV calendar source cannot be safely projected.");
            foreach (var invite in parsed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                events.Add(invite.Event with
                {
                    Id = StableId(settings.AccountId, "dav-event", invite.Event.ExternalUid ?? invite.Event.Id),
                    ExternalUid = invite.Event.ExternalUid ?? invite.Event.Id,
                    SourceAccountId = settings.AccountId
                });
            }
        }

        var contacts = new List<Contact>();
        foreach (var item in addressBookObjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var raw = AdmitObject(item?.RawVCard, ref remainingInputCharacters);
            var parsed = VCardContactParser.Parse(raw, ContactParseLimits, cancellationToken);
            if (parsed.Count > MaximumPreparedContacts - contacts.Count)
                throw new InvalidDataException("DAV contact count exceeds the import limit.");
            foreach (var contact in parsed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                contacts.Add(contact with
                {
                    Id = StableId(settings.AccountId, "dav-contact", contact.Id),
                    SourceAccountId = settings.AccountId
                });
            }
        }

        // No local write begins until both complete returned object sets have
        // passed admission and projection. The two store calls are not atomic.
        cancellationToken.ThrowIfCancellationRequested();
        await store.UpsertCalendarEventsAsync(events.ToArray(), cancellationToken);
        await store.UpsertContactsAsync(contacts.ToArray(), cancellationToken);

        return new DavSyncSummary(
            settings.AccountId,
            events.Count,
            contacts.Count,
            DateTimeOffset.UtcNow);
    }

    private static string AdmitObject(string? raw, ref int remainingCharacters)
    {
        if (raw is null || raw.Length == 0 ||
            raw.Length > MaximumObjectCharacters || raw.Length > remainingCharacters)
            throw new InvalidDataException("DAV response contains an unavailable or oversized object.");
        remainingCharacters -= raw.Length;
        return raw;
    }

    public Task CreateOrUpdateEventAsync(
        DavAccountSettings settings,
        CalendarEvent eventToSave,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Calendar server changes are paused until this account can safely confirm them. The event was not sent."));

    public Task DeleteEventAsync(
        DavAccountSettings settings,
        string eventId,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Calendar server changes are paused until this account can safely confirm them. The deletion was not sent."));

    private async Task<string> ReadSecretAsync(
        DavAccountSettings settings,
        CancellationToken cancellationToken)
    {
        var secret = await secretStore.ReadAsync(settings.CredentialSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException("DAV credential is unavailable. Reconnect the account and retry.");
        }

        return secret;
    }

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
