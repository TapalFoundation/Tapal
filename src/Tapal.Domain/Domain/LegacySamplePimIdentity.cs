namespace Tapal.Core.Domain;

/// <summary>
/// Fixed identifiers used by an earlier sample PIM seeder. Matching is a
/// conservative review boundary, not proof that a current row was seeded.
/// </summary>
public static class LegacySamplePimIdentity
{
    public const string MayaContactId = "sample-contact-maya";
    public const string FinanceContactId = "sample-contact-finance";
    public const string AssistantContactId = "sample-contact-assistant";
    public const string SecurityContactId = "sample-contact-security";
    public const string BoardReviewEventId = "sample-event-board-review";
    // A matching UID is a review candidate even if a later write changed the row ID.
    // A legitimate import can reuse it; this is not a deletion or ownership proof.
    public const string BoardReviewExternalUid = "tapal-sample-board-review";

    public static bool IsContactIdCandidate(string? contactId) =>
        contactId is MayaContactId or FinanceContactId or AssistantContactId or SecurityContactId;

    public static bool IsContactCandidate(Contact contact) =>
        IsContactIdCandidate(contact.Id) ||
        LegacySampleMailboxIdentity.IsReservedAccountId(contact.SourceAccountId);

    public static bool IsCalendarEventIdCandidate(string? eventId) =>
        string.Equals(eventId, BoardReviewEventId, StringComparison.Ordinal);

    public static bool IsCalendarIdentityCandidate(string? eventId, string? externalUid, string? sourceAccountId) =>
        IsCalendarEventIdCandidate(eventId) ||
        string.Equals(externalUid, BoardReviewExternalUid, StringComparison.Ordinal) ||
        LegacySampleMailboxIdentity.IsReservedAccountId(sourceAccountId);

    public static bool IsCalendarCandidate(CalendarEvent calendarEvent) =>
        IsCalendarIdentityCandidate(calendarEvent.Id, calendarEvent.ExternalUid, calendarEvent.SourceAccountId);
}
