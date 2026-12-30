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
    private const int MaximumStoredPimCheckpointCharacters = 64 * 1024 * 1024;
    // Matches the direct Graph client's aggregate page-item and contact-folder budgets.
    private const int MaximumPimObservationItems = 10_000;
    private const int MaximumPimContactFolders = 6_400;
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
        cancellationToken.ThrowIfCancellationRequested();
        HoldUnboundGraphPimSync();
        if ((options.CalendarDeltaLink is not null && string.IsNullOrWhiteSpace(options.CalendarDeltaLink)) ||
            (options.ContactsDeltaLink is not null && string.IsNullOrWhiteSpace(options.ContactsDeltaLink)))
            throw new InvalidDataException("An explicit Microsoft Graph delta cursor cannot be blank.");
        var token = await ReadTokenAsync(settings, cancellationToken);
        options = string.IsNullOrWhiteSpace(options.ContactFolderId)
            ? options with { ContactFolderId = settings.ContactFolderId }
            : options;
        var effectiveOptions = await ApplyStoredCursorsAsync(settings, options, cancellationToken);
        var eventResult = await ReadCalendarResultAsync(settings, token, effectiveOptions, cancellationToken);
        if (!eventResult.IsComplete)
            throw new InvalidDataException("Microsoft Graph returned an incomplete calendar page chain; local rows and checkpoints were preserved.");
        eventResult = SnapshotPimResult(eventResult, cancellationToken);

        var contactRead = await ReadContactResultAsync(settings, token, effectiveOptions, cancellationToken);
        if (!contactRead.IsComplete)
            throw new InvalidDataException("Microsoft Graph returned an incomplete contact page chain; local rows and checkpoints were preserved.");
        var contactResult = ValidateAndFoldContactDeltaRead(settings, effectiveOptions,
            SnapshotContactResult(contactRead, cancellationToken));
        // The checkpoint may replay after an interrupted local write. A Graph
        // contact without one stable provider identity cannot be assigned a
        // repeatable local key or reconciled with a later provider tombstone.
        if (contactResult.Items.Any(contact =>
                string.IsNullOrWhiteSpace(contact.Id) ||
                string.IsNullOrWhiteSpace(contact.ExternalUid) ||
                !string.Equals(contact.Id, contact.ExternalUid, StringComparison.Ordinal)) ||
            (contactResult.DeletedProviderIds?.Any(string.IsNullOrWhiteSpace) ?? false))
            throw new InvalidDataException("Microsoft Graph returned a contact change without one stable provider ID.");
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
                Id = StableId(settings.AccountId, "graph-contact", contact.ExternalUid!),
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
            null,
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
            effectiveOptions.ContactFolderId,
            effectiveOptions.StartsAfter,
            effectiveOptions.EndsBefore,
            effectiveOptions.MaxContacts,
            contacts.Length,
            deletedContactCount,
            contactResult.ContactDeltaProvenance is not null &&
            contactResult.ContactDeltaProvenance.FolderReads.All(folder => folder.StartedAtFolderDeltaPath)
                ? "full-delta-readback"
                : string.IsNullOrWhiteSpace(effectiveOptions.ContactsDeltaLink)
                    ? "full-delta-readback" : "incremental-replay",
            contactResult.ProviderSyncCursor,
            contactResult.ProviderSyncCursorKind,
            contactResult.IsComplete,
            completedAt,
            cancellationToken);

        return new PersonalInformationSyncSummary(settings.AccountId, events.Length, contacts.Length, completedAt);
    }

    private static void HoldUnboundGraphPimSync()
    {
        // The legacy checkpoint is keyed by account ID, without provider
        // principal, account incarnation, calendar-window custody or an atomic effect commit.
        // Stop before reading a token, replaying a URL or changing local rows.
        throw new NotSupportedException(
            "Microsoft Graph calendar and contact sync is held until provider identity, cursor ownership and local effects can be committed together. No provider read or local change was made.");
    }

    public Task UpsertCalendarEventAsync(
        GraphAccountSettings settings,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Microsoft Graph calendar changes are paused until Tapal can verify the account, event family, and provider revision. Keep this event locally; no change was sent to Microsoft Graph."));

    public Task DeleteCalendarEventAsync(
        GraphAccountSettings settings,
        string eventId,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Microsoft Graph calendar changes are paused until Tapal can verify the account, event family, and provider revision. Keep this event locally; no deletion was sent to Microsoft Graph."));

    public Task UpsertContactAsync(
        GraphAccountSettings settings,
        Contact contact,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(new GraphContactMutationHeldException());
    }

    public Task DeleteContactAsync(
        GraphAccountSettings settings,
        string contactId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException(new GraphContactMutationHeldException());
    }

    private async Task<ProviderCalendarEventIdentity> ResolveProviderEventIdentityAsync(
        string eventId,
        string accountId,
        CancellationToken cancellationToken)
    {
        var identity = await store.GetProviderCalendarEventIdentityAsync(eventId, accountId, cancellationToken);
        if (identity is null || !string.Equals(identity.EventId, eventId, StringComparison.Ordinal) ||
            !string.Equals(identity.AccountId, accountId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(identity.ProviderEventId))
            throw new InvalidOperationException("The selected calendar event has no verified mapping for this provider account.");
        return identity;
    }

    private async Task<string> ReadTokenAsync(
        GraphAccountSettings settings,
        CancellationToken cancellationToken)
    {
        HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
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
        string? contactFolderId,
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

        var providerState = GraphJsonSerializer.Serialize(new GraphPimSyncCheckpointState(
            Provider: "graph",
            Resource: resource,
            Mode: mode,
            StartsAfterUtc: startsAfter.ToUniversalTime(),
            EndsBeforeUtc: endsBefore.ToUniversalTime(),
            MaxItems: maxItems,
            ImportedCount: importedCount,
            DeletedCount: deletedCount,
            ContactFolderId: resource == "contacts" ? contactFolderId : null,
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
        if (calendarDeltaLink is null)
        {
            var checkpoint = await checkpointStore.ReadSyncCheckpointAsync(
                settings.AccountId,
                "pim:graph:calendar",
                cancellationToken);
            calendarDeltaLink = ReusableCursor(checkpoint, "calendar", "graph-odata-deltaLink");
        }

        if (contactsDeltaLink is null)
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
        if (client is not IGraphPersonalInformationStateClient stateClient)
            throw new NotSupportedException("Microsoft Graph calendar sync requires a complete provider page-chain observation.");
        return await stateClient.ListCalendarEventSyncResultAsync(settings, token, options, cancellationToken)
            ?? throw new InvalidDataException("Microsoft Graph returned no calendar page-chain result.");
    }

    private async Task<GraphPimReadResult<Contact>> ReadContactResultAsync(
        GraphAccountSettings settings,
        string token,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (client is not IGraphPersonalInformationStateClient stateClient)
            throw new NotSupportedException("Microsoft Graph contact sync requires a complete provider page-chain observation.");
        return await stateClient.ListContactSyncResultAsync(settings, token, options, cancellationToken)
            ?? throw new InvalidDataException("Microsoft Graph returned no contact page-chain result.");
    }

    private static GraphPimReadResult<T> SnapshotPimResult<T>(
        GraphPimReadResult<T> result, CancellationToken cancellationToken)
    {
        var items = SnapshotBoundedList(result.Items, MaximumPimObservationItems,
            "Microsoft Graph PIM items", cancellationToken);
        var deleted = result.DeletedProviderIds is null ? Array.Empty<string>() :
            SnapshotBoundedList(result.DeletedProviderIds, MaximumPimObservationItems,
                "Microsoft Graph PIM tombstones", cancellationToken);
        if (items.Length > MaximumPimObservationItems - deleted.Length)
            throw new InvalidDataException("Microsoft Graph PIM observation exceeds its aggregate item limit.");
        return result with { Items = items, DeletedProviderIds = deleted };
    }

    private static GraphPimReadResult<Contact> SnapshotContactResult(
        GraphPimReadResult<Contact> result, CancellationToken cancellationToken)
    {
        var snapshot = SnapshotPimResult(result, cancellationToken);
        if (snapshot.ContactDeltaProvenance is not { } provenance)
            return snapshot;

        // The folder receipt is consumed by ValidateAndFoldContactDeltaRead.
        // Bound its nested lists before that method enumerates them.
        var folderIds = SnapshotBoundedList(provenance.FolderIds, MaximumPimContactFolders,
            "Microsoft Graph contact folder IDs", cancellationToken);
        var folders = SnapshotBoundedList(provenance.FolderReads, MaximumPimContactFolders,
            "Microsoft Graph contact folder receipts", cancellationToken);
        var capturedFolders = new GraphContactFolderRead[folders.Length];
        var changesCount = 0;
        for (var index = 0; index < folders.Length; index++)
        {
            var changes = SnapshotBoundedList(folders[index].OrderedChanges,
                MaximumPimObservationItems - changesCount,
                "Microsoft Graph contact folder changes", cancellationToken);
            changesCount += changes.Length;
            capturedFolders[index] = folders[index] with { OrderedChanges = changes };
        }
        return snapshot with
        {
            ContactDeltaProvenance = provenance with
            {
                FolderIds = folderIds,
                FolderReads = capturedFolders
            }
        };
    }

    private static T[] SnapshotBoundedList<T>(IReadOnlyList<T>? source, int maximum,
        string description, CancellationToken cancellationToken)
    {
        if (source is null)
            throw new InvalidDataException($"{description} are missing.");
        var reportedCount = source.Count;
        if (reportedCount < 0 || reportedCount > maximum)
            throw new InvalidDataException($"{description} exceed their supported limit.");
        var captured = new List<T>(reportedCount);
        foreach (var item in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (captured.Count == maximum || item is null)
                throw new InvalidDataException($"{description} exceed their supported limit or contain a missing item.");
            captured.Add(item);
        }
        return captured.ToArray();
    }

    private static GraphPimReadResult<Contact> ValidateAndFoldContactDeltaRead(
        GraphAccountSettings settings,
        GraphPimSyncOptions options,
        GraphPimReadResult<Contact> result)
    {
        // Older/non-HTTP clients do not emit a per-folder read receipt. This
        // checks the new result before local effects; it does not turn the
        // legacy whole-map checkpoint into a reusable v2 cursor.
        var provenance = result.ContactDeltaProvenance;
        if (provenance is null) return result;

        var selectedFolderId = string.IsNullOrWhiteSpace(options.ContactFolderId)
            ? null : options.ContactFolderId.Trim();
        if (!string.Equals(provenance.AccountId, settings.AccountId, StringComparison.Ordinal) ||
            !string.Equals(provenance.SelectedFolderId, selectedFolderId, StringComparison.Ordinal) ||
            provenance.InventoryRunId == Guid.Empty ||
            provenance.HasCompleteFolderInventory != (selectedFolderId is null) ||
            provenance.FolderIds.Count < provenance.FolderReads.Count ||
            (selectedFolderId is not null &&
             (provenance.FolderIds.Count != 1 ||
              !string.Equals(provenance.FolderIds[0], selectedFolderId, StringComparison.Ordinal))) ||
            provenance.FolderIds.Any(string.IsNullOrWhiteSpace) ||
            provenance.FolderIds.Distinct(StringComparer.Ordinal).Count() != provenance.FolderIds.Count ||
            (result.IsComplete && provenance.FolderReads.Count != provenance.FolderIds.Count) ||
            (!result.IsComplete && provenance.FolderReads.Count == 0))
            throw new InvalidDataException("Microsoft Graph contact read has inconsistent folder provenance.");

        var live = new List<Contact>();
        var deleted = new List<string>();
        var providerFolders = new Dictionary<string, string>(StringComparer.Ordinal);
        var lastChanges = new Dictionary<string, GraphContactDeltaChange>(StringComparer.Ordinal);
        for (var index = 0; index < provenance.FolderReads.Count; index++)
        {
            var folder = provenance.FolderReads[index];
            if (!string.Equals(folder.FolderId, provenance.FolderIds[index], StringComparison.Ordinal) ||
                folder.IssuanceId == Guid.Empty || !folder.StartedAtFolderDeltaPath ||
                (folder.TerminalDeltaLink is null &&
                 (result.IsComplete || index != provenance.FolderReads.Count - 1)) ||
                (!result.IsComplete &&
                 provenance.FolderReads.Count == provenance.FolderIds.Count &&
                 index == provenance.FolderReads.Count - 1 &&
                 folder.TerminalDeltaLink is not null))
                throw new InvalidDataException("Microsoft Graph contact read has an incomplete folder receipt.");

            foreach (var change in folder.OrderedChanges)
            {
                if (!string.Equals(change.FolderId, folder.FolderId, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(change.ProviderContactId) ||
                    (providerFolders.TryGetValue(change.ProviderContactId, out var earlierFolder) &&
                     !string.Equals(earlierFolder, folder.FolderId, StringComparison.Ordinal)))
                    throw new InvalidDataException("Microsoft Graph contact delta has ambiguous provider identity or folder provenance.");
                providerFolders[change.ProviderContactId] = folder.FolderId;
                switch (change.Kind)
                {
                    case GraphContactDeltaChangeKind.Upsert when change.Contact is not null &&
                        string.Equals(change.Contact.Id, change.ProviderContactId, StringComparison.Ordinal) &&
                        string.Equals(change.Contact.ExternalUid, change.ProviderContactId, StringComparison.Ordinal):
                        live.Add(change.Contact);
                        break;
                    case GraphContactDeltaChangeKind.Delete when change.Contact is null:
                        deleted.Add(change.ProviderContactId);
                        break;
                    default:
                        throw new InvalidDataException("Microsoft Graph contact delta has an invalid ordered change.");
                }

                // Graph may repeat the same entity within a delta walk. Keep
                // the ordered receipt, then apply only its last observed state
                // for this folder so a delete followed by an upsert survives.
                lastChanges[change.ProviderContactId] = change;
            }
        }

        if (!live.SequenceEqual(result.Items) ||
            !(result.DeletedProviderIds ?? []).SequenceEqual(
                deleted.Distinct(StringComparer.Ordinal)))
            throw new InvalidDataException("Microsoft Graph contact delta flattened effects differ from its ordered folder receipts.");

        var foldedChanges = lastChanges.Values.ToArray();
        return result with
        {
            Items = foldedChanges
                .Where(change => change.Kind == GraphContactDeltaChangeKind.Upsert)
                .Select(change => change.Contact!)
                .ToArray(),
            DeletedProviderIds = foldedChanges
                .Where(change => change.Kind == GraphContactDeltaChangeKind.Delete)
                .Select(change => change.ProviderContactId)
                .ToArray()
        };
    }

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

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

        if (string.IsNullOrWhiteSpace(checkpoint.ProviderState) ||
            checkpoint.ProviderState.Length > MaximumStoredPimCheckpointCharacters)
            throw new InvalidDataException("The saved Microsoft Graph sync checkpoint is malformed or oversized.");
        int providerStateBytes;
        try { providerStateBytes = new UTF8Encoding(false, true).GetByteCount(checkpoint.ProviderState); }
        catch (EncoderFallbackException error)
        { throw new InvalidDataException("The saved Microsoft Graph sync checkpoint has invalid Unicode.", error); }
        if (providerStateBytes > MaximumStoredPimCheckpointCharacters)
            throw new InvalidDataException("The saved Microsoft Graph sync checkpoint exceeds its byte limit.");

        try
        {
            var state = GraphJsonSerializer.Deserialize<GraphPimSyncCheckpointState>(checkpoint.ProviderState);
            if (state is null)
                throw new InvalidDataException("The saved Microsoft Graph sync checkpoint is empty.");
            if (string.IsNullOrWhiteSpace(state.Provider) ||
                string.IsNullOrWhiteSpace(state.Resource) ||
                string.IsNullOrWhiteSpace(state.Mode) ||
                state.StartsAfterUtc == default ||
                state.EndsBeforeUtc == default ||
                state.EndsBeforeUtc < state.StartsAfterUtc ||
                state.CompletedAtUtc == default ||
                state.MaxItems < 0 ||
                state.ImportedCount < 0 ||
                state.DeletedCount < 0)
                throw new InvalidDataException("The saved Microsoft Graph sync checkpoint has an incomplete envelope.");
            if (!state.IsComplete ||
                !string.Equals(state.Provider, "graph", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(state.Resource, resource, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(state.ProviderSyncCursorKind, cursorKind, StringComparison.Ordinal) ||
                !string.Equals(
                    state.ContactFolderId ?? string.Empty,
                    contactFolderId ?? string.Empty,
                    StringComparison.Ordinal))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(state.ProviderSyncCursor))
                throw new InvalidDataException("The saved Microsoft Graph delta cursor is blank.");

            return state.ProviderSyncCursor;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The saved Microsoft Graph sync checkpoint is malformed.", error);
        }
    }
}

/// <summary>Graph contact mutation was refused before provider dispatch.</summary>
public sealed class GraphContactMutationHeldException : NotSupportedException
{
    public GraphContactMutationHeldException()
        : base("Microsoft Graph contact changes are held until the contact has a verified tenant, user, account-incarnation and provider-resource witness with conditional local acknowledgement.")
    {
    }
}
