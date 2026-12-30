using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

/// <summary>Calendar/contact scope and read budgets for Microsoft Graph.</summary>
/// <remarks>
/// Delta readers apply MaxEvents and MaxContacts between page requests and always
/// return an entire fetched page, including tombstones. A delta result may therefore
/// exceed its item budget by the remainder of one provider page. Non-delta list
/// readers retain strict item limits.
/// </remarks>
public sealed record GraphPimSyncOptions(
    DateTimeOffset StartsAfter,
    DateTimeOffset EndsBefore,
    int MaxEvents = 500,
    int MaxContacts = 1000,
    string? CalendarDeltaLink = null,
    string? ContactsDeltaLink = null,
    string? ContactFolderId = null);

public sealed record GraphContactFolderInfo(
    string Id,
    string DisplayName);

// These are read receipts, not durable cursor authority. In particular, the
// originating provider principal and the local contact/checkpoint commit are
// not attested here. A cursor must not be promoted solely from this result.
public enum GraphContactDeltaChangeKind
{
    Upsert,
    Delete
}

public sealed record GraphContactDeltaChange(
    string FolderId,
    string ProviderContactId,
    GraphContactDeltaChangeKind Kind,
    Contact? Contact);

public sealed record GraphContactFolderRead(
    string FolderId,
    IReadOnlyList<GraphContactDeltaChange> OrderedChanges,
    string? TerminalDeltaLink,
    Guid IssuanceId,
    bool StartedAtFolderDeltaPath);

public sealed record GraphContactDeltaReadProvenance(
    string AccountId,
    string? SelectedFolderId,
    Guid InventoryRunId,
    bool HasCompleteFolderInventory,
    IReadOnlyList<string> FolderIds,
    IReadOnlyList<GraphContactFolderRead> FolderReads);

public sealed record GraphPimReadResult<T>(
    IReadOnlyList<T> Items,
    string? ProviderSyncCursor = null,
    string? ProviderSyncCursorKind = null,
    bool IsComplete = true,
    IReadOnlyList<string>? DeletedProviderIds = null,
    GraphContactDeltaReadProvenance? ContactDeltaProvenance = null);

public interface IGraphPersonalInformationClient
{
    Task<IReadOnlyList<CalendarEvent>> ListCalendarEventsAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<Contact>> ListContactsAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken);

    Task<string?> UpsertCalendarEventAsync(
        GraphAccountSettings settings,
        string accessToken,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken);

    Task DeleteCalendarEventAsync(
        GraphAccountSettings settings,
        string accessToken,
        string eventId,
        CancellationToken cancellationToken);

    Task<string?> UpsertContactAsync(
        GraphAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken);

    Task DeleteContactAsync(
        GraphAccountSettings settings,
        string accessToken,
        string contactId,
        CancellationToken cancellationToken);
}

public interface IGraphPersonalInformationStateClient : IGraphPersonalInformationClient
{
    Task<GraphPimReadResult<CalendarEvent>> ListCalendarEventSyncResultAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken);

    Task<GraphPimReadResult<Contact>> ListContactSyncResultAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken);
}

public interface IGraphContactPhotoClient
{
    Task<ContactPhotoDownload> DownloadContactPhotoAsync(
        GraphAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken);
}

public interface IGraphContactFolderClient
{
    Task<IReadOnlyList<GraphContactFolderInfo>> ListContactFoldersAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken);
}
