using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.Providers.Gmail;

public sealed class GmailPersonalInformationSyncService
{
    private readonly IGmailPersonalInformationClient client;
    private readonly IPersonalInformationService store;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;

    public GmailPersonalInformationSyncService(
        IGmailPersonalInformationClient client,
        IPersonalInformationService store,
        ISecretStore secretStore,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null)
    {
        this.client = client;
        this.store = store;
        this.secretStore = secretStore;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
    }

    public async Task<PersonalInformationSyncSummary> SyncAsync(
        GmailAccountSettings settings,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(settings, cancellationToken);
        var effectiveOptions = await ApplyStoredCursorsAsync(settings, options, cancellationToken);
        var eventResult = await ReadCalendarResultAsync(settings, token, effectiveOptions, cancellationToken);
        var contactResult = await ReadContactResultAsync(settings, token, effectiveOptions, cancellationToken);
        var events = eventResult.Items
            .Select(calendarEvent => calendarEvent with
            {
                Id = StableId(settings.AccountId, "gmail-calendar", calendarEvent.ExternalUid ?? calendarEvent.Id),
                SourceAccountId = settings.AccountId
            })
            .ToArray();
        var contacts = contactResult.Items
            .Select(contact => contact with
            {
                Id = StableId(settings.AccountId, "gmail-contact", contact.Id),
                ExternalUid = string.IsNullOrWhiteSpace(contact.ExternalUid) ? contact.Id : contact.ExternalUid,
                SourceAccountId = settings.AccountId
            })
            .ToArray();

        await store.UpsertCalendarEventsAsync(events, cancellationToken);
        await store.UpsertContactsAsync(contacts, cancellationToken);
        var deletedCalendarCount = await DeleteProviderCalendarTombstonesAsync(
            settings,
            eventResult.DeletedProviderIds ?? [],
            cancellationToken);
        var deletedContactCount = await DeleteProviderContactTombstonesAsync(
            settings,
            contactResult.DeletedProviderIds ?? [],
            cancellationToken);

        var completedAt = DateTimeOffset.UtcNow;
        await SaveCheckpointAsync(
            settings,
            "calendar",
            effectiveOptions.StartsAfter,
            effectiveOptions.EndsBefore,
            effectiveOptions.MaxEvents,
            events.Length,
            deletedCalendarCount,
            string.IsNullOrWhiteSpace(effectiveOptions.CalendarSyncToken) ? "full-readback" : "incremental-replay",
            eventResult.ProviderSyncCursor,
            eventResult.ProviderSyncCursorKind,
            eventResult.IsComplete,
            completedAt,
            cancellationToken);
        await SaveCheckpointAsync(
            settings,
            "contacts",
            effectiveOptions.StartsAfter,
            effectiveOptions.EndsBefore,
            effectiveOptions.MaxContacts,
            contacts.Length,
            deletedContactCount,
            string.IsNullOrWhiteSpace(effectiveOptions.ContactsSyncToken) ? "full-readback" : "incremental-replay",
            contactResult.ProviderSyncCursor,
            contactResult.ProviderSyncCursorKind,
            contactResult.IsComplete,
            completedAt,
            cancellationToken);

        return new PersonalInformationSyncSummary(settings.AccountId, events.Length, contacts.Length, completedAt);
    }

    public async Task UpsertCalendarEventAsync(
        GmailAccountSettings settings,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(settings, cancellationToken);
        var providerEventId = await client.UpsertCalendarEventAsync(settings, token, calendarEvent, cancellationToken);
        var eventToStore = calendarEvent with
        {
            ExternalUid = string.IsNullOrWhiteSpace(providerEventId)
                ? calendarEvent.ExternalUid
                : providerEventId,
            SourceAccountId = settings.AccountId
        };
        await store.UpsertCalendarEventsAsync([eventToStore], cancellationToken);
    }

    public async Task DeleteCalendarEventAsync(
        GmailAccountSettings settings,
        string eventId,
        CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(settings, cancellationToken);
        var providerEventId = await ResolveProviderEventIdAsync(eventId, cancellationToken);
        await client.DeleteCalendarEventAsync(settings, token, providerEventId, cancellationToken);
        await store.DeleteCalendarEventAsync(eventId, cancellationToken);
    }

    public async Task UpsertContactAsync(
        GmailAccountSettings settings,
        Contact contact,
        CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(settings, cancellationToken);
        var providerContactId = await client.UpsertContactAsync(settings, token, contact, cancellationToken);
        var contactToStore = contact with
        {
            ExternalUid = string.IsNullOrWhiteSpace(providerContactId)
                ? contact.ExternalUid
                : providerContactId,
            SourceAccountId = settings.AccountId
        };
        await store.UpsertContactsAsync([contactToStore], cancellationToken);
    }

    public async Task DeleteContactAsync(
        GmailAccountSettings settings,
        string contactId,
        CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(settings, cancellationToken);
        var providerContactId = await ResolveProviderContactIdAsync(contactId, cancellationToken);
        await client.DeleteContactAsync(settings, token, providerContactId, cancellationToken);
        await store.DeleteContactsAsync([contactId], cancellationToken);
    }

    private async Task<string> ResolveProviderEventIdAsync(
        string eventId,
        CancellationToken cancellationToken)
    {
        var page = await store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, eventId),
            new PageRequest(0, 25),
            cancellationToken);
        var match = page.Items.FirstOrDefault(calendarEvent =>
            string.Equals(calendarEvent.Id, eventId, StringComparison.Ordinal));
        return string.IsNullOrWhiteSpace(match?.ExternalUid)
            ? eventId
            : match.ExternalUid!;
    }

    private async Task<string> ResolveProviderContactIdAsync(
        string contactId,
        CancellationToken cancellationToken)
    {
        var page = await store.ListContactsAsync(
            new ContactQuery(contactId, 25),
            new PageRequest(0, 25),
            cancellationToken);
        var match = page.Items.FirstOrDefault(contact =>
            string.Equals(contact.Id, contactId, StringComparison.Ordinal));
        return string.IsNullOrWhiteSpace(match?.ExternalUid)
            ? contactId
            : match.ExternalUid!;
    }

    private async Task<string> ReadTokenAsync(
        GmailAccountSettings settings,
        CancellationToken cancellationToken)
    {
        if (oauthAccessTokenProvider is not null)
        {
            return await oauthAccessTokenProvider.GetAccessTokenAsync(
                "gmail",
                settings.CredentialSecretName,
                cancellationToken);
        }

        var token = await secretStore.ReadAsync(settings.CredentialSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"Missing OAuth token '{settings.CredentialSecretName}' for Gmail PIM sync.");
        }

        return token;
    }

    private async Task SaveCheckpointAsync(
        GmailAccountSettings settings,
        string resource,
        DateTimeOffset startsAfter,
        DateTimeOffset endsBefore,
        int maxItems,
        int importedCount,
        int deletedCount,
        string mode,
        string? providerSyncCursor,
        string? providerSyncCursorKind,
        bool isComplete,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        if (store is not ILocalMailStore checkpointStore)
        {
            return;
        }

        var providerState = JsonSerializer.Serialize(new PimSyncCheckpointState(
            Provider: "gmail",
            Resource: resource,
            Mode: mode,
            StartsAfterUtc: startsAfter.ToUniversalTime(),
            EndsBeforeUtc: endsBefore.ToUniversalTime(),
            MaxItems: maxItems,
            ImportedCount: importedCount,
            DeletedCount: deletedCount,
            ProviderSyncCursor: providerSyncCursor,
            ProviderSyncCursorKind: providerSyncCursorKind,
            IsComplete: isComplete,
            CompletedAtUtc: completedAt.ToUniversalTime()));
        await checkpointStore.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                settings.AccountId,
                $"pim:gmail:{resource}",
                providerState,
                completedAt),
            cancellationToken);
    }

    private async Task<GmailPimSyncOptions> ApplyStoredCursorsAsync(
        GmailAccountSettings settings,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (store is not ILocalMailStore checkpointStore)
        {
            return options;
        }

        var calendarSyncToken = options.CalendarSyncToken;
        if (string.IsNullOrWhiteSpace(calendarSyncToken))
        {
            var checkpoint = await checkpointStore.ReadSyncCheckpointAsync(
                settings.AccountId,
                "pim:gmail:calendar",
                cancellationToken);
            calendarSyncToken = ReusableCursor(checkpoint, "calendar", "google-calendar-nextSyncToken");
        }

        var contactsSyncToken = options.ContactsSyncToken;
        if (string.IsNullOrWhiteSpace(contactsSyncToken))
        {
            var checkpoint = await checkpointStore.ReadSyncCheckpointAsync(
                settings.AccountId,
                "pim:gmail:contacts",
                cancellationToken);
            contactsSyncToken = ReusableCursor(checkpoint, "contacts", "google-people-nextSyncToken");
        }

        return options with
        {
            CalendarSyncToken = calendarSyncToken,
            ContactsSyncToken = contactsSyncToken
        };
    }

    private async Task<int> DeleteProviderCalendarTombstonesAsync(
        GmailAccountSettings settings,
        IReadOnlyList<string> deletedProviderIds,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var providerId in deletedProviderIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal))
        {
            await store.DeleteCalendarEventAsync(
                StableId(settings.AccountId, "gmail-calendar", providerId),
                cancellationToken);
            count++;
        }

        return count;
    }

    private async Task<int> DeleteProviderContactTombstonesAsync(
        GmailAccountSettings settings,
        IReadOnlyList<string> deletedProviderIds,
        CancellationToken cancellationToken)
    {
        var contactIds = deletedProviderIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Select(providerId => StableId(settings.AccountId, "gmail-contact", providerId))
            .ToArray();
        await store.DeleteContactsAsync(contactIds, cancellationToken);
        return contactIds.Length;
    }

    private async Task<GmailPimReadResult<CalendarEvent>> ReadCalendarResultAsync(
        GmailAccountSettings settings,
        string token,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (client is IGmailPersonalInformationStateClient stateClient)
        {
            return await stateClient.ListCalendarEventSyncResultAsync(settings, token, options, cancellationToken);
        }

        return new GmailPimReadResult<CalendarEvent>(
            await client.ListCalendarEventsAsync(settings, token, options, cancellationToken));
    }

    private async Task<GmailPimReadResult<Contact>> ReadContactResultAsync(
        GmailAccountSettings settings,
        string token,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (client is IGmailPersonalInformationStateClient stateClient)
        {
            return await stateClient.ListContactSyncResultAsync(settings, token, options, cancellationToken);
        }

        return new GmailPimReadResult<Contact>(
            await client.ListContactsAsync(settings, token, options, cancellationToken));
    }

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed record PimSyncCheckpointState(
        string Provider,
        string Resource,
        string Mode,
        DateTimeOffset StartsAfterUtc,
        DateTimeOffset EndsBeforeUtc,
        int MaxItems,
        int ImportedCount,
        int DeletedCount,
        string? ProviderSyncCursor,
        string? ProviderSyncCursorKind,
        bool IsComplete,
        DateTimeOffset CompletedAtUtc);

    private static string? ReusableCursor(
        SyncCheckpoint? checkpoint,
        string resource,
        string cursorKind)
    {
        if (checkpoint is null)
        {
            return null;
        }

        try
        {
            var state = JsonSerializer.Deserialize<PimSyncCheckpointState>(checkpoint.ProviderState);
            if (state is null ||
                !state.IsComplete ||
                !string.Equals(state.Provider, "gmail", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(state.Resource, resource, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(state.ProviderSyncCursorKind, cursorKind, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(state.ProviderSyncCursor))
            {
                return null;
            }

            return state.ProviderSyncCursor;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
