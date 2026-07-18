using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

public sealed record GmailPimSyncOptions(
    DateTimeOffset StartsAfter,
    DateTimeOffset EndsBefore,
    int MaxEvents = 500,
    int MaxContacts = 1000,
    string? CalendarSyncToken = null,
    string? ContactsSyncToken = null);

public sealed record GmailPimReadResult<T>(
    IReadOnlyList<T> Items,
    string? ProviderSyncCursor = null,
    string? ProviderSyncCursorKind = null,
    bool IsComplete = true,
    IReadOnlyList<string>? DeletedProviderIds = null);

public interface IGmailPersonalInformationClient
{
    Task<IReadOnlyList<CalendarEvent>> ListCalendarEventsAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<Contact>> ListContactsAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken);

    Task<string?> UpsertCalendarEventAsync(
        GmailAccountSettings settings,
        string accessToken,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken);

    Task DeleteCalendarEventAsync(
        GmailAccountSettings settings,
        string accessToken,
        string eventId,
        CancellationToken cancellationToken);

    Task<string?> UpsertContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken);

    Task DeleteContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        string contactId,
        CancellationToken cancellationToken);
}

public interface IGmailPersonalInformationStateClient : IGmailPersonalInformationClient
{
    Task<GmailPimReadResult<CalendarEvent>> ListCalendarEventSyncResultAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken);

    Task<GmailPimReadResult<Contact>> ListContactSyncResultAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken);
}

public interface IGmailContactPhotoClient
{
    Task<ContactPhotoDownload> DownloadContactPhotoAsync(
        GmailAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken);
}
