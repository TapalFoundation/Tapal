using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.Providers.Graph;

public sealed class GraphPersonalInformationSyncService
{
    private readonly IGraphPersonalInformationClient client;
    private readonly IPersonalInformationService store;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;

    public GraphPersonalInformationSyncService(
        IGraphPersonalInformationClient client,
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
        GraphAccountSettings settings,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(settings, cancellationToken);
        options = string.IsNullOrWhiteSpace(options.ContactFolderId)
            ? options with { ContactFolderId = settings.ContactFolderId }
            : options;
        var effectiveOptions = await ApplyStoredCursorsAsync(settings, options, cancellationToken);
        var eventResult = await ReadCalendarResultAsync(settings, token, effectiveOptions, cancellationToken);
        var contactResult = await ReadContactResultAsync(settings, token, effectiveOptions, cancellationToken);
        var events = eventResult.Items
            .Select(calendarEvent => calendarEvent with
            {
                Id = StableId(settings.AccountId, "graph-calendar", calendarEvent.ExternalUid ?? calendarEvent.Id),
                SourceAccountId = settings.AccountId
            })
            .ToArray();
        var contacts = contactResult.Items
            .Select(contact => contact with
            {
                Id = StableId(settings.AccountId, "graph-contact", contact.Id),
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
            string.IsNullOrWhiteSpace(effectiveOptions.CalendarDeltaLink) ? "full-delta-readback" : "incremental-replay",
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
            string.IsNullOrWhiteSpace(effectiveOptions.ContactsDeltaLink) ? "full-delta-readback" : "incremental-replay",
            contactResult.ProviderSyncCursor,
            contactResult.ProviderSyncCursorKind,
            contactResult.IsComplete,
            completedAt,
            cancellationToken);

        return new PersonalInformationSyncSummary(settings.AccountId, events.Length, contacts.Length, completedAt);
    }

    public async Task UpsertCalendarEventAsync(
        GraphAccountSettings settings,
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
        GraphAccountSettings settings,
        string eventId,
        CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(settings, cancellationToken);
        var providerEventId = await ResolveProviderEventIdAsync(eventId, cancellationToken);
        await client.DeleteCalendarEventAsync(settings, token, providerEventId, cancellationToken);
        await store.DeleteCalendarEventAsync(eventId, cancellationToken);
    }

    public async Task UpsertContactAsync(
        GraphAccountSettings settings,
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
        GraphAccountSettings settings,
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
        GraphAccountSettings settings,
        CancellationToken cancellationToken)
    {
        if (oauthAccessTokenProvider is not null)
        {
            return await oauthAccessTokenProvider.GetAccessTokenAsync(
                "microsoft-graph",
                settings.CredentialSecretName,
                cancellationToken);
        }

        var token = await secretStore.ReadAsync(settings.CredentialSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"Missing OAuth token '{settings.CredentialSecretName}' for Microsoft Graph PIM sync.");
        }

        return token;
    }

    private async Task SaveCheckpointAsync(
        GraphAccountSettings settings,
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
            Provider: "graph",
            Resource: resource,
            Mode: mode,
            StartsAfterUtc: startsAfter.ToUniversalTime(),
            EndsBeforeUtc: endsBefore.ToUniversalTime(),
            MaxItems: maxItems,
            ImportedCount: importedCount,
            DeletedCount: deletedCount,
            ContactFolderId: resource == "contacts" ? settings.ContactFolderId : null,
            ProviderSyncCursor: providerSyncCursor,
            ProviderSyncCursorKind: providerSyncCursorKind,
            IsComplete: isComplete,
            CompletedAtUtc: completedAt.ToUniversalTime()));
        await checkpointStore.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                settings.AccountId,
                $"pim:graph:{resource}",
                providerState,
                completedAt),
            cancellationToken);
    }

    private async Task<GraphPimSyncOptions> ApplyStoredCursorsAsync(
        GraphAccountSettings settings,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (store is not ILocalMailStore checkpointStore)
        {
            return options;
        }

        var calendarDeltaLink = options.CalendarDeltaLink;
        var contactsDeltaLink = options.ContactsDeltaLink;
        if (string.IsNullOrWhiteSpace(calendarDeltaLink))
        {
            var checkpoint = await checkpointStore.ReadSyncCheckpointAsync(
                settings.AccountId,
                "pim:graph:calendar",
                cancellationToken);
            calendarDeltaLink = ReusableCursor(checkpoint, "calendar", "graph-odata-deltaLink");
        }

        if (string.IsNullOrWhiteSpace(contactsDeltaLink))
        {
            var checkpoint = await checkpointStore.ReadSyncCheckpointAsync(
                settings.AccountId,
                "pim:graph:contacts",
                cancellationToken);
            contactsDeltaLink = ReusableCursor(
                checkpoint,
                "contacts",
                "graph-contact-folder-deltaLinks",
                options.ContactFolderId);
        }

        return options with
        {
            CalendarDeltaLink = calendarDeltaLink,
            ContactsDeltaLink = contactsDeltaLink
        };
    }

    private async Task<int> DeleteProviderCalendarTombstonesAsync(
        GraphAccountSettings settings,
        IReadOnlyList<string> deletedProviderIds,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var providerId in deletedProviderIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal))
        {
            await store.DeleteCalendarEventAsync(
                StableId(settings.AccountId, "graph-calendar", providerId),
                cancellationToken);
            count++;
        }

        return count;
    }

    private async Task<int> DeleteProviderContactTombstonesAsync(
        GraphAccountSettings settings,
        IReadOnlyList<string> deletedProviderIds,
        CancellationToken cancellationToken)
    {
        var contactIds = deletedProviderIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Select(id => StableId(settings.AccountId, "graph-contact", id))
            .ToArray();
        if (contactIds.Length == 0)
        {
            return 0;
        }

        await store.DeleteContactsAsync(contactIds, cancellationToken);
        return contactIds.Length;
    }

    private async Task<GraphPimReadResult<CalendarEvent>> ReadCalendarResultAsync(
        GraphAccountSettings settings,
        string token,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (client is IGraphPersonalInformationStateClient stateClient)
        {
            return await stateClient.ListCalendarEventSyncResultAsync(settings, token, options, cancellationToken);
        }

        return new GraphPimReadResult<CalendarEvent>(
            await client.ListCalendarEventsAsync(settings, token, options, cancellationToken));
    }

    private async Task<GraphPimReadResult<Contact>> ReadContactResultAsync(
        GraphAccountSettings settings,
        string token,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (client is IGraphPersonalInformationStateClient stateClient)
        {
            return await stateClient.ListContactSyncResultAsync(settings, token, options, cancellationToken);
        }

        return new GraphPimReadResult<Contact>(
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
        string? ContactFolderId,
        string? ProviderSyncCursor,
        string? ProviderSyncCursorKind,
        bool IsComplete,
        DateTimeOffset CompletedAtUtc);

    private static string? ReusableCursor(
        SyncCheckpoint? checkpoint,
        string resource,
        string cursorKind,
        string? contactFolderId = null)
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
                !string.Equals(state.Provider, "graph", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(state.Resource, resource, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(state.ProviderSyncCursorKind, cursorKind, StringComparison.Ordinal) ||
                !string.Equals(
                    state.ContactFolderId ?? string.Empty,
                    contactFolderId ?? string.Empty,
                    StringComparison.Ordinal) ||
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
