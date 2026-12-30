using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

public sealed record GmailPimSyncOptions(
    DateTimeOffset StartsAfter,
    DateTimeOffset EndsBefore,
    int MaxEvents = 500,
    int MaxContacts = 1000,
    string? CalendarSyncToken = null,
    string? ContactsSyncToken = null,
    bool UnfilteredPrimaryCalendar = false);

public sealed record GmailPimReadResult<T>(
    IReadOnlyList<T> Items,
    string? ProviderSyncCursor = null,
    string? ProviderSyncCursorKind = null,
    bool IsComplete = true,
    IReadOnlyList<string>? DeletedProviderIds = null);

public enum GmailPimSyncPhase
{
    SelectionVerified,
    CalendarReadComplete,
    PeopleReadComplete,
    Committing
}

public enum GmailPimSyncResource
{
    Calendar,
    Contacts
}

/// <summary>A PIM read was rejected before the paired local observation could commit.</summary>
public sealed class GmailPimPermissionRejectedException : InvalidOperationException
{
    public GmailPimSyncResource Resource { get; }

    public GmailPimPermissionRejectedException(GmailPimSyncResource resource)
        : base(resource == GmailPimSyncResource.Calendar
            ? "Google Calendar rejected this read. Reconnect the account to review Calendar consent or provider policy."
            : "Google People rejected this read. Reconnect the account to review Contacts consent or provider policy.") =>
        Resource = resource;
}

/// <summary>An incremental provider cursor expired; retained rows and checkpoints need reviewed reconciliation.</summary>
public sealed class GmailPimExpiredSyncTokenException : InvalidOperationException
{
    public GmailPimSyncResource Resource { get; }

    public GmailPimExpiredSyncTokenException(GmailPimSyncResource resource)
        : base(resource == GmailPimSyncResource.Calendar
            ? "Google Calendar rejected its stored sync token. Reviewed full-read reconciliation is required before another calendar sync."
            : "Google People rejected its stored sync token. Reviewed full-read reconciliation is required before another contact sync.") =>
        Resource = resource;
}

/// <summary>No remote contact write began because local ownership could not be proved.</summary>
public sealed class GmailContactPreDispatchHoldException : InvalidOperationException
{
    public GmailContactPreDispatchHoldException()
        : base("The selected contact's local provider custody could not be verified before dispatch.") { }
}

/// <summary>The provider may have accepted a write, but the reviewed local row could not be acknowledged.</summary>
public sealed class GmailContactAcknowledgementHoldException : InvalidOperationException
{
    public GmailContactAcknowledgementHoldException()
        : base("Google may have accepted the contact write, but its resource response or local acknowledgement could not be verified. Refresh and reconcile before retrying.") { }
}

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

    // Raw contact writes cannot prove local-store custody. Built-in writes use
    // the assembly-internal admitted path after a retained writer review.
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

/// <summary>Returns only a fully traversed, bounded People inventory for local contact admission.</summary>
public interface IGmailCompleteContactImportClient
{
    Task<IReadOnlyList<Contact>> ListCompleteContactsForImportAsync(
        GmailAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken);
}

/// <summary>Reports completed pages without implying a provider snapshot or a percentage.</summary>
public sealed record GmailContactImportProgress(
    GmailContactImportPhase Phase,
    int PagesRead = 0,
    int ContactsRead = 0);

public enum GmailContactImportPhase
{
    Verifying,
    Reading,
    Committing
}

public interface IGmailCompleteContactImportProgressClient : IGmailCompleteContactImportClient
{
    Task<IReadOnlyList<Contact>> ListCompleteContactsForImportAsync(
        GmailAccountSettings settings,
        string accessToken,
        IProgress<GmailContactImportProgress>? progress,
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
