using Tapal.Core.Domain;

namespace Tapal.Providers.Dav;

public interface IDavPersonalInformationClient
{
    Task<IReadOnlyList<DavCalendarObject>> ListCalendarObjectsAsync(
        DavAccountSettings settings,
        string secret,
        DavSyncOptions options,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DavAddressBookObject>> ListAddressBookObjectsAsync(
        DavAccountSettings settings,
        string secret,
        DavSyncOptions options,
        CancellationToken cancellationToken);

    Task PutCalendarEventAsync(
        DavAccountSettings settings,
        string secret,
        CalendarEvent eventToSave,
        CancellationToken cancellationToken);

    Task DeleteCalendarEventAsync(
        DavAccountSettings settings,
        string secret,
        string eventId,
        CancellationToken cancellationToken);
}
