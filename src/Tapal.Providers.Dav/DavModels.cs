using Tapal.Core.Domain;

namespace Tapal.Providers.Dav;

public sealed record DavAccountSettings(
    string AccountId,
    string DisplayName,
    Uri? CalendarEndpoint,
    Uri? ContactsEndpoint,
    string CredentialSecretName,
    MailAuthenticationKind AuthenticationKind);

public sealed record DavSyncOptions(
    DateTimeOffset StartsAfter,
    DateTimeOffset EndsBefore,
    int MaxCalendarObjects = 500,
    int MaxContacts = 1000);

public sealed record DavCalendarObject(
    string ResourceId,
    string RawIcs,
    string? ETag = null);

public sealed record DavAddressBookObject(
    string ResourceId,
    string RawVCard,
    string? ETag = null);

public sealed record DavSyncSummary(
    string AccountId,
    int CalendarEventsImported,
    int ContactsImported,
    DateTimeOffset CompletedAt);
