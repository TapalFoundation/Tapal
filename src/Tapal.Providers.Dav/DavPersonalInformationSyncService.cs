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
        var secret = await ReadSecretAsync(settings, cancellationToken);
        var calendarObjects = settings.CalendarEndpoint is null
            ? []
            : await client.ListCalendarObjectsAsync(settings, secret, options, cancellationToken);
        var addressBookObjects = settings.ContactsEndpoint is null
            ? []
            : await client.ListAddressBookObjectsAsync(settings, secret, options, cancellationToken);

        var events = calendarObjects
            .SelectMany(item => icsCalendarService.ParseInvites(item.RawIcs))
            .Select(invite => invite.Event with
            {
                Id = StableId(settings.AccountId, "dav-event", invite.Event.ExternalUid ?? invite.Event.Id),
                ExternalUid = invite.Event.ExternalUid ?? invite.Event.Id,
                SourceAccountId = settings.AccountId
            })
            .ToArray();
        var contacts = addressBookObjects
            .SelectMany(item => VCardContactParser.Parse(item.RawVCard))
            .Select(contact => contact with
            {
                Id = StableId(settings.AccountId, "dav-contact", contact.Id),
                SourceAccountId = settings.AccountId
            })
            .ToArray();

        await store.UpsertCalendarEventsAsync(events, cancellationToken);
        await store.UpsertContactsAsync(contacts, cancellationToken);

        return new DavSyncSummary(
            settings.AccountId,
            events.Length,
            contacts.Length,
            DateTimeOffset.UtcNow);
    }

    public async Task CreateOrUpdateEventAsync(
        DavAccountSettings settings,
        CalendarEvent eventToSave,
        CancellationToken cancellationToken)
    {
        var secret = await ReadSecretAsync(settings, cancellationToken);
        await client.PutCalendarEventAsync(settings, secret, eventToSave, cancellationToken);
        await store.UpsertCalendarEventsAsync(
            [eventToSave with { SourceAccountId = settings.AccountId }],
            cancellationToken);
    }

    public async Task DeleteEventAsync(
        DavAccountSettings settings,
        string eventId,
        CancellationToken cancellationToken)
    {
        var secret = await ReadSecretAsync(settings, cancellationToken);
        await client.DeleteCalendarEventAsync(settings, secret, eventId, cancellationToken);
        await store.DeleteCalendarEventAsync(eventId, cancellationToken);
    }

    private async Task<string> ReadSecretAsync(
        DavAccountSettings settings,
        CancellationToken cancellationToken)
    {
        var secret = await secretStore.ReadAsync(settings.CredentialSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException($"Missing DAV credential '{settings.CredentialSecretName}' for {settings.DisplayName}.");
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
