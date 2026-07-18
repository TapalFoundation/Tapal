using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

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

public sealed record GraphPimReadResult<T>(
    IReadOnlyList<T> Items,
    string? ProviderSyncCursor = null,
    string? ProviderSyncCursorKind = null,
    bool IsComplete = true,
    IReadOnlyList<string>? DeletedProviderIds = null);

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
