namespace Tapal.Core.Contracts;

public sealed record PersonalInformationSyncSummary(
    string AccountId,
    int CalendarEventsImported,
    int ContactsImported,
    DateTimeOffset CompletedAt);
