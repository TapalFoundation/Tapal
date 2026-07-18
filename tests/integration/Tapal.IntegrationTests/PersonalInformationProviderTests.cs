using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Dav;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.IntegrationTests;

public sealed class PersonalInformationProviderTests
{
    [Fact]
    public async Task Dav_sync_imports_caldav_events_and_carddav_contacts()
    {
        using var fixture = PimFixture.Create("tapal.dav.secret");
        var settings = new DavAccountSettings(
            "reader@example.com",
            "DAV",
            new Uri("https://dav.example.com/cal/"),
            new Uri("https://dav.example.com/card/"),
            "tapal.dav.secret",
            MailAuthenticationKind.AppPassword);
        var service = new DavPersonalInformationSyncService(new FakeDavClient(), fixture.Store, fixture.SecretStore);

        var result = await service.SyncAsync(
            settings,
            new DavSyncOptions(
                DateTimeOffset.Parse("2026-05-22T00:00:00Z"),
                DateTimeOffset.Parse("2026-05-30T00:00:00Z")),
            CancellationToken.None);
        var contacts = await fixture.Store.ListContactsAsync(new ContactQuery("Maya", 10), new PageRequest(0, 10), CancellationToken.None);
        var events = await fixture.Store.ListCalendarEventsAsync(new CalendarEventQuery(null, null, "Review"), new PageRequest(0, 10), CancellationToken.None);

        Assert.Equal(1, result.CalendarEventsImported);
        Assert.Equal(1, result.ContactsImported);
        Assert.Equal("reader@example.com", Assert.Single(contacts.Items).SourceAccountId);
        Assert.Equal("reader@example.com", Assert.Single(events.Items).SourceAccountId);
    }

    [Fact]
    public async Task Native_gmail_and_graph_pim_sync_write_the_unified_store()
    {
        using var fixture = PimFixture.Create("tapal.oauth.secret");
        var gmail = new GmailPersonalInformationSyncService(
            new FakeGmailPimClient(),
            fixture.Store,
            fixture.SecretStore);
        var graph = new GraphPersonalInformationSyncService(
            new FakeGraphPimClient(),
            fixture.Store,
            fixture.SecretStore);

        var gmailSummary = await gmail.SyncAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "tapal.oauth.secret"),
            new GmailPimSyncOptions(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7)),
            CancellationToken.None);
        var graphSummary = await graph.SyncAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "tapal.oauth.secret"),
            new GraphPimSyncOptions(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7)),
            CancellationToken.None);
        var contacts = await fixture.Store.ListContactsAsync(new ContactQuery("native", 10), new PageRequest(0, 10), CancellationToken.None);
        var events = await fixture.Store.ListCalendarEventsAsync(new CalendarEventQuery(null, null, "native"), new PageRequest(0, 10), CancellationToken.None);
        var gmailCalendarCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("gmail", "pim:gmail:calendar", CancellationToken.None);
        var gmailContactsCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("gmail", "pim:gmail:contacts", CancellationToken.None);
        var graphCalendarCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:calendar", CancellationToken.None);
        var graphContactsCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:contacts", CancellationToken.None);

        Assert.Equal(1, gmailSummary.CalendarEventsImported);
        Assert.Equal(1, graphSummary.ContactsImported);
        Assert.Equal(2, contacts.Total);
        Assert.Equal(2, events.Total);
        Assert.Equal(
            ["gmail", "graph"],
            contacts.Items
                .Select(contact => contact.SourceAccountId ?? string.Empty)
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(
            ["gmail", "graph"],
            events.Items
                .Select(calendarEvent => calendarEvent.SourceAccountId ?? string.Empty)
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.NotNull(gmailCalendarCheckpoint);
        Assert.NotNull(gmailContactsCheckpoint);
        Assert.NotNull(graphCalendarCheckpoint);
        Assert.NotNull(graphContactsCheckpoint);
        Assert.Contains("\"Provider\":\"gmail\"", gmailCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Resource\":\"calendar\"", gmailCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ImportedCount\":1", gmailCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursor\":\"gmail-calendar-sync-token\"", gmailCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursorKind\":\"google-calendar-nextSyncToken\"", gmailCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"IsComplete\":true", gmailCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Provider\":\"gmail\"", gmailContactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Resource\":\"contacts\"", gmailContactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursor\":\"gmail-people-sync-token\"", gmailContactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursorKind\":\"google-people-nextSyncToken\"", gmailContactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Provider\":\"graph\"", graphCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Resource\":\"calendar\"", graphCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursor\":\"graph-calendar-delta-link\"", graphCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursorKind\":\"graph-odata-deltaLink\"", graphCalendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Provider\":\"graph\"", graphContactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Resource\":\"contacts\"", graphContactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("graph-contacts-delta-link", graphContactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursorKind\":\"graph-contact-folder-deltaLinks\"", graphContactsCheckpoint.ProviderState, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gmail_pim_sync_replays_stored_sync_tokens_and_deletes_provider_tombstones()
    {
        using var fixture = PimFixture.Create("tapal.oauth.secret");
        var client = new FakeGmailPimClient
        {
            CalendarResult = new GmailPimReadResult<CalendarEvent>(
                [],
                "new-calendar-token",
                "google-calendar-nextSyncToken",
                true,
                ["provider-deleted-event"]),
            ContactResult = new GmailPimReadResult<Contact>(
                [],
                "new-people-token",
                "google-people-nextSyncToken",
                true,
                ["people/deleted-contact"])
        };
        var service = new GmailPersonalInformationSyncService(
            client,
            fixture.Store,
            fixture.SecretStore);
        var deletedEventLocalId = StableId("gmail", "gmail-calendar", "provider-deleted-event");
        var deletedContactLocalId = StableId("gmail", "gmail-contact", "people/deleted-contact");
        var now = DateTimeOffset.Parse("2026-06-23T10:00:00Z");
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                NativeEvent(deletedEventLocalId, "Deleted provider event") with
                {
                    ExternalUid = "provider-deleted-event"
                }
            ],
            CancellationToken.None);
        await fixture.Store.UpsertContactsAsync(
            [new Contact(deletedContactLocalId, "Deleted Contact", ["deleted@example.com"])],
            CancellationToken.None);
        await fixture.Store.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                "gmail",
                "pim:gmail:calendar",
                SyncCheckpointJson("calendar", "old-calendar-token", "google-calendar-nextSyncToken", now),
                now),
            CancellationToken.None);
        await fixture.Store.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                "gmail",
                "pim:gmail:contacts",
                SyncCheckpointJson("contacts", "old-people-token", "google-people-nextSyncToken", now),
                now),
            CancellationToken.None);

        var summary = await service.SyncAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "tapal.oauth.secret"),
            new GmailPimSyncOptions(now.AddDays(-7), now.AddDays(7)),
            CancellationToken.None);

        var events = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "Deleted provider event"),
            new PageRequest(0, 10),
            CancellationToken.None);
        var contacts = await fixture.Store.ListContactsAsync(
            new ContactQuery("Deleted Contact", 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var calendarCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("gmail", "pim:gmail:calendar", CancellationToken.None);
        var contactsCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("gmail", "pim:gmail:contacts", CancellationToken.None);

        Assert.Equal("old-calendar-token", client.LastCalendarOptions?.CalendarSyncToken);
        Assert.Equal("old-people-token", client.LastContactOptions?.ContactsSyncToken);
        Assert.Equal(0, summary.CalendarEventsImported);
        Assert.Equal(0, summary.ContactsImported);
        Assert.Equal(0, events.Total);
        Assert.Equal(0, contacts.Total);
        Assert.NotNull(calendarCheckpoint);
        Assert.NotNull(contactsCheckpoint);
        Assert.Contains("\"Mode\":\"incremental-replay\"", calendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"DeletedCount\":1", calendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursor\":\"new-calendar-token\"", calendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"Mode\":\"incremental-replay\"", contactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"DeletedCount\":1", contactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursor\":\"new-people-token\"", contactsCheckpoint.ProviderState, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_pim_sync_replays_stored_calendar_delta_link_and_deletes_provider_tombstones()
    {
        using var fixture = PimFixture.Create("tapal.oauth.secret");
        var client = new FakeGraphPimClient
        {
            CalendarResult = new GraphPimReadResult<CalendarEvent>(
                [],
                "new-graph-calendar-delta-link",
                "graph-odata-deltaLink",
                true,
                ["graph-deleted-event"])
        };
        var service = new GraphPersonalInformationSyncService(
            client,
            fixture.Store,
            fixture.SecretStore);
        var deletedEventLocalId = StableId("graph", "graph-calendar", "graph-deleted-event");
        var now = DateTimeOffset.Parse("2026-06-23T10:00:00Z");
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                NativeEvent(deletedEventLocalId, "Deleted Graph provider event") with
                {
                    ExternalUid = "graph-deleted-event"
                }
            ],
            CancellationToken.None);
        await fixture.Store.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                "graph",
                "pim:graph:calendar",
                SyncCheckpointJson("calendar", "old-graph-delta-link", "graph-odata-deltaLink", now, "graph"),
                now),
            CancellationToken.None);

        var summary = await service.SyncAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "tapal.oauth.secret"),
            new GraphPimSyncOptions(now.AddDays(-7), now.AddDays(7)),
            CancellationToken.None);

        var events = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "Deleted Graph provider event"),
            new PageRequest(0, 10),
            CancellationToken.None);
        var calendarCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:calendar", CancellationToken.None);

        Assert.Equal("old-graph-delta-link", client.LastCalendarOptions?.CalendarDeltaLink);
        Assert.Equal(0, summary.CalendarEventsImported);
        Assert.Equal(0, events.Total);
        Assert.NotNull(calendarCheckpoint);
        Assert.Contains("\"Mode\":\"incremental-replay\"", calendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"DeletedCount\":1", calendarCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursor\":\"new-graph-calendar-delta-link\"", calendarCheckpoint.ProviderState, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_pim_sync_replays_stored_contact_folder_delta_links_and_deletes_provider_tombstones()
    {
        using var fixture = PimFixture.Create("tapal.oauth.secret");
        var oldCursor = GraphContactDeltaCursorJson("folder-a", "old-graph-contact-delta-link");
        var newCursor = GraphContactDeltaCursorJson("folder-a", "new-graph-contact-delta-link");
        var client = new FakeGraphPimClient
        {
            ContactResult = new GraphPimReadResult<Contact>(
                [],
                newCursor,
                "graph-contact-folder-deltaLinks",
                true,
                ["graph-deleted-contact"])
        };
        var service = new GraphPersonalInformationSyncService(
            client,
            fixture.Store,
            fixture.SecretStore);
        var deletedContactLocalId = StableId("graph", "graph-contact", "graph-deleted-contact");
        var now = DateTimeOffset.Parse("2026-06-23T10:00:00Z");
        await fixture.Store.UpsertContactsAsync(
            [new Contact(deletedContactLocalId, "Deleted Graph Contact", ["deleted.graph@example.com"])],
            CancellationToken.None);
        await fixture.Store.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                "graph",
                "pim:graph:contacts",
                SyncCheckpointJson("contacts", oldCursor, "graph-contact-folder-deltaLinks", now, "graph"),
                now),
            CancellationToken.None);

        var summary = await service.SyncAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "tapal.oauth.secret"),
            new GraphPimSyncOptions(now.AddDays(-7), now.AddDays(7)),
            CancellationToken.None);

        var contacts = await fixture.Store.ListContactsAsync(
            new ContactQuery("Deleted Graph Contact", 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var contactsCheckpoint = await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:contacts", CancellationToken.None);

        Assert.Equal(oldCursor, client.LastContactOptions?.ContactsDeltaLink);
        Assert.Equal(0, summary.ContactsImported);
        Assert.Equal(0, contacts.Total);
        Assert.NotNull(contactsCheckpoint);
        Assert.Contains("\"Mode\":\"incremental-replay\"", contactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"DeletedCount\":1", contactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("new-graph-contact-delta-link", contactsCheckpoint.ProviderState, StringComparison.Ordinal);
        Assert.Contains("\"ProviderSyncCursorKind\":\"graph-contact-folder-deltaLinks\"", contactsCheckpoint.ProviderState, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Native_gmail_and_graph_pim_writeback_reconciles_returned_provider_ids()
    {
        using var fixture = PimFixture.Create("tapal.oauth.secret");
        var gmailClient = new FakeGmailPimClient();
        var graphClient = new FakeGraphPimClient();
        var gmail = new GmailPersonalInformationSyncService(
            gmailClient,
            fixture.Store,
            fixture.SecretStore);
        var graph = new GraphPersonalInformationSyncService(
            graphClient,
            fixture.Store,
            fixture.SecretStore);

        await gmail.UpsertCalendarEventAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "tapal.oauth.secret"),
            NativeEvent("local-gmail-created", "Gmail writeback reconciliation") with
            {
                ExternalUid = "local-before-gmail"
            },
            CancellationToken.None);
        await graph.UpsertCalendarEventAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "tapal.oauth.secret"),
            NativeEvent("local-graph-created", "Graph writeback reconciliation") with
            {
                ExternalUid = "local-before-graph"
            },
            CancellationToken.None);

        var events = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "writeback reconciliation"),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Equal(2, events.Total);
        Assert.Contains(events.Items, item =>
            item.Id == "local-gmail-created" &&
            item.ExternalUid == "gmail-provider-created" &&
            item.SourceAccountId == "gmail");
        Assert.Contains(events.Items, item =>
            item.Id == "local-graph-created" &&
            item.ExternalUid == "graph-provider-created" &&
            item.SourceAccountId == "graph");

        await gmail.DeleteCalendarEventAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "tapal.oauth.secret"),
            "local-gmail-created",
            CancellationToken.None);
        await graph.DeleteCalendarEventAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "tapal.oauth.secret"),
            "local-graph-created",
            CancellationToken.None);

        Assert.Equal(["gmail-provider-created"], gmailClient.DeletedEventIds);
        Assert.Equal(["graph-provider-created"], graphClient.DeletedEventIds);
        var afterDelete = await fixture.Store.ListCalendarEventsAsync(
            new CalendarEventQuery(null, null, "writeback reconciliation"),
            new PageRequest(0, 10),
            CancellationToken.None);
        Assert.Equal(0, afterDelete.Total);
    }

    [Fact]
    public async Task Native_gmail_and_graph_contact_writeback_reconciles_returned_provider_ids_and_delete_targets()
    {
        using var fixture = PimFixture.Create("tapal.oauth.secret");
        var gmailClient = new FakeGmailPimClient();
        var graphClient = new FakeGraphPimClient();
        var gmail = new GmailPersonalInformationSyncService(
            gmailClient,
            fixture.Store,
            fixture.SecretStore);
        var graph = new GraphPersonalInformationSyncService(
            graphClient,
            fixture.Store,
            fixture.SecretStore);

        await gmail.UpsertContactAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "tapal.oauth.secret"),
            new Contact("local-gmail-contact", "Gmail Contact", ["gmail.contact@example.com"]),
            CancellationToken.None);
        await graph.UpsertContactAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "tapal.oauth.secret"),
            new Contact("local-graph-contact", "Graph Contact", ["graph.contact@example.com"]),
            CancellationToken.None);
        var contactsBeforeDelete = await fixture.Store.ListContactsAsync(
            new ContactQuery("Contact", 10),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Contains(contactsBeforeDelete.Items, contact =>
            contact.Id == "local-gmail-contact" && contact.SourceAccountId == "gmail");
        Assert.Contains(contactsBeforeDelete.Items, contact =>
            contact.Id == "local-graph-contact" && contact.SourceAccountId == "graph");

        await gmail.DeleteContactAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "tapal.oauth.secret"),
            "local-gmail-contact",
            CancellationToken.None);
        await graph.DeleteContactAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "tapal.oauth.secret"),
            "local-graph-contact",
            CancellationToken.None);

        var gmailContacts = await fixture.Store.ListContactsAsync(
            new ContactQuery("local-gmail-contact", 10),
            new PageRequest(0, 10),
            CancellationToken.None);
        var graphContacts = await fixture.Store.ListContactsAsync(
            new ContactQuery("local-graph-contact", 10),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Equal("Gmail Contact", gmailClient.LastUpsertedContact?.DisplayName);
        Assert.Equal("Graph Contact", graphClient.LastUpsertedContact?.DisplayName);
        Assert.Equal(["people/gmail-provider-created"], gmailClient.DeletedContactIds);
        Assert.Equal(["graph-provider-created-contact"], graphClient.DeletedContactIds);
        Assert.Equal(0, gmailContacts.Total);
        Assert.Equal(0, graphContacts.Total);
    }

    [Fact]
    public async Task Gmail_http_calendar_readback_maps_provider_events_to_calendar_model()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "items": [
                {
                  "id": "gmail-provider-read",
                  "iCalUID": "gmail-ical-read",
                  "summary": "Gmail readback review",
                  "location": "Board room",
                  "start": { "dateTime": "2026-06-01T09:00:00", "timeZone": "America/New_York" },
                  "end": { "dateTime": "2026-06-01T10:00:00", "timeZone": "America/New_York" },
                  "organizer": { "email": "host@example.com" },
                  "attendees": [
                    { "email": "reader@example.com" },
                    { "email": "maya@example.com" }
                  ],
                  "recurrence": [ "RRULE:FREQ=WEEKLY;BYDAY=MO,WE;COUNT=4" ],
                  "reminders": {
                    "useDefault": false,
                    "overrides": [
                      { "method": "popup", "minutes": 15 },
                      { "method": "email", "minutes": 60 }
                    ]
                  },
                  "transparency": "transparent"
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            calendarBaseUri: new Uri("https://calendar.example.test/calendar/v3/"));

        var events = await client.ListCalendarEventsAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 25),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.StartsWith("https://calendar.example.test/calendar/v3/calendars/primary/events?", request.Uri?.ToString(), StringComparison.Ordinal);
        Assert.Contains("timeMin=", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("timeMax=", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("maxResults=25", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal("gmail-token", request.AuthorizationParameter);
        var calendarEvent = Assert.Single(events);
        Assert.Equal("gmail-provider-read", calendarEvent.Id);
        Assert.Equal("gmail-provider-read", calendarEvent.ExternalUid);
        Assert.Equal("Gmail readback review", calendarEvent.Summary);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero), calendarEvent.StartsAt);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero), calendarEvent.EndsAt);
        Assert.Equal("Board room", calendarEvent.Location);
        Assert.Equal("host@example.com", calendarEvent.OrganizerEmail);
        Assert.Equal(["reader@example.com", "maya@example.com"], calendarEvent.AttendeeEmails);
        Assert.Equal("FREQ=WEEKLY;BYDAY=MO,WE;COUNT=4", calendarEvent.RecurrenceRule);
        Assert.Equal(15, calendarEvent.ReminderMinutesBefore);
        Assert.Equal([15, 60], calendarEvent.ReminderOffsetsMinutesBefore);
        Assert.Equal("America/New_York", calendarEvent.TimeZoneId);
        Assert.Equal("Free", calendarEvent.AvailabilityStatus);
    }

    [Fact]
    public async Task Graph_http_calendar_readback_maps_provider_events_to_calendar_model()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "value": [
                {
                  "id": "graph-provider-read",
                  "iCalUId": "graph-ical-read",
                  "subject": "Graph readback review",
                  "start": { "dateTime": "2026-06-01T09:00:00", "timeZone": "Eastern Standard Time" },
                  "end": { "dateTime": "2026-06-01T10:00:00", "timeZone": "Eastern Standard Time" },
                  "location": { "displayName": "Board room" },
                  "organizer": { "emailAddress": { "address": "host@example.com" } },
                  "attendees": [
                    { "emailAddress": { "address": "reader@example.com" }, "type": "required" },
                    { "emailAddress": { "address": "maya@example.com" }, "type": "required" }
                  ],
                  "isReminderOn": true,
                  "reminderMinutesBeforeStart": 15,
                  "showAs": "tentative",
                  "recurrence": {
                    "pattern": {
                      "type": "weekly",
                      "interval": 1,
                      "daysOfWeek": [ "monday", "wednesday" ]
                    },
                    "range": {
                      "type": "numbered",
                      "startDate": "2026-06-01",
                      "numberOfOccurrences": 4
                    }
                  }
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var events = await client.ListCalendarEventsAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 25),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.StartsWith("https://graph.example.test/v1.0/me/calendarView?", request.Uri?.ToString(), StringComparison.Ordinal);
        Assert.Contains("startDateTime=", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("endDateTime=", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("$top=25", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal("graph-token", request.AuthorizationParameter);
        var calendarEvent = Assert.Single(events);
        Assert.Equal("graph-provider-read", calendarEvent.Id);
        Assert.Equal("graph-provider-read", calendarEvent.ExternalUid);
        Assert.Equal("Graph readback review", calendarEvent.Summary);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero), calendarEvent.StartsAt);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero), calendarEvent.EndsAt);
        Assert.Equal("Board room", calendarEvent.Location);
        Assert.Equal("host@example.com", calendarEvent.OrganizerEmail);
        Assert.Equal(["reader@example.com", "maya@example.com"], calendarEvent.AttendeeEmails);
        Assert.Equal("FREQ=WEEKLY;BYDAY=MO,WE;COUNT=4", calendarEvent.RecurrenceRule);
        Assert.Equal(15, calendarEvent.ReminderMinutesBefore);
        Assert.Equal([15], calendarEvent.ReminderOffsetsMinutesBefore);
        Assert.Equal("America/New_York", calendarEvent.TimeZoneId);
        Assert.Equal("Tentative", calendarEvent.AvailabilityStatus);
    }

    [Fact]
    public async Task Graph_http_calendar_sync_result_uses_delta_endpoint_and_captures_delta_link()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "@odata.deltaLink": "https://graph.example.test/v1.0/me/calendarView/delta?$deltatoken=calendar-delta",
              "value": [
                {
                  "id": "graph-delta-event",
                  "subject": "Graph delta review",
                  "start": { "dateTime": "2026-06-01T09:00:00", "timeZone": "UTC" },
                  "end": { "dateTime": "2026-06-01T10:00:00", "timeZone": "UTC" },
                  "isReminderOn": false,
                  "showAs": "busy"
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var result = await client.ListCalendarEventSyncResultAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 25),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.StartsWith("https://graph.example.test/v1.0/me/calendarView/delta?", request.Uri?.ToString(), StringComparison.Ordinal);
        Assert.Contains("startDateTime=", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("endDateTime=", request.Uri?.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("$select=", request.Uri?.Query, StringComparison.Ordinal);
        Assert.True(result.IsComplete);
        Assert.Equal("https://graph.example.test/v1.0/me/calendarView/delta?$deltatoken=calendar-delta", result.ProviderSyncCursor);
        Assert.Equal("graph-odata-deltaLink", result.ProviderSyncCursorKind);
        Assert.Equal("graph-delta-event", Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Graph_http_calendar_sync_result_replays_delta_link_and_surfaces_removed_tombstone()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "@odata.deltaLink": "https://graph.example.test/v1.0/me/calendarView/delta?$deltatoken=calendar-next",
              "value": [
                {
                  "id": "graph-removed-event",
                  "@removed": { "reason": "deleted" }
                },
                {
                  "id": "graph-active-event",
                  "subject": "Graph active after replay",
                  "start": { "dateTime": "2026-06-01T09:00:00", "timeZone": "UTC" },
                  "end": { "dateTime": "2026-06-01T10:00:00", "timeZone": "UTC" },
                  "isReminderOn": false,
                  "showAs": "busy"
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var result = await client.ListCalendarEventSyncResultAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 25,
                CalendarDeltaLink: "https://graph.example.test/v1.0/me/calendarView/delta?$deltatoken=calendar-old"),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://graph.example.test/v1.0/me/calendarView/delta?$deltatoken=calendar-old", request.Uri?.ToString());
        Assert.True(result.IsComplete);
        Assert.Equal("https://graph.example.test/v1.0/me/calendarView/delta?$deltatoken=calendar-next", result.ProviderSyncCursor);
        Assert.Equal(["graph-removed-event"], result.DeletedProviderIds);
        Assert.Equal("graph-active-event", Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Gmail_http_contacts_readback_maps_people_connections_to_contacts()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "connections": [
                {
                  "resourceName": "people/c123",
                  "names": [
                    { "displayName": "Maya Chen" }
                  ],
                  "emailAddresses": [
                    { "value": "maya@example.com" },
                    { "value": "maya.alt@example.com" }
                  ],
                  "organizations": [
                    { "name": "Board Office" }
                  ],
                  "biographies": [
                    { "value": "Prefers concise prep." }
                  ],
                  "photos": [
                    { "url": "https://people.example.test/photo/maya.jpg" }
                  ],
                  "metadata": {
                    "deleted": false
                  }
                },
                {
                  "resourceName": "people/deleted",
                  "names": [
                    { "displayName": "Deleted Person" }
                  ],
                  "metadata": {
                    "deleted": true
                  }
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            peopleBaseUri: new Uri("https://people.example.test/v1/"));

        var contacts = await client.ListContactsAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 25),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.StartsWith("https://people.example.test/v1/people/me/connections?", request.Uri?.ToString(), StringComparison.Ordinal);
        Assert.Contains("pageSize=25", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("personFields=names,emailAddresses,organizations,biographies,metadata,photos", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal("gmail-token", request.AuthorizationParameter);
        var contact = Assert.Single(contacts);
        Assert.Equal("people/c123", contact.Id);
        Assert.Equal("Maya Chen", contact.DisplayName);
        Assert.Equal(["maya@example.com", "maya.alt@example.com"], contact.EmailAddresses);
        Assert.Equal("Board Office", contact.Organization);
        Assert.Equal("Prefers concise prep.", contact.Notes);
        Assert.Equal("people/c123", contact.ExternalUid);
        Assert.Equal("https://people.example.test/photo/maya.jpg", contact.PhotoUri);
    }

    [Fact]
    public async Task Gmail_http_contact_writeback_creates_updates_and_deletes_people_contacts()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "resourceName": "people/new-contact"
            }
            """,
            """
            {
              "resourceName": "people/existing-contact",
              "metadata": {
                "sources": [
                  { "type": "CONTACT", "id": "existing-contact", "etag": "old-etag" }
                ]
              }
            }
            """,
            """
            {
              "resourceName": "people/existing-contact"
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            peopleBaseUri: new Uri("https://people.example.test/v1/"));

        var createdId = await client.UpsertContactAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new Contact("local-new", "New Contact", ["new@example.com"], "New Co", "New note"),
            CancellationToken.None);
        var updatedId = await client.UpsertContactAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new Contact("local-existing", "Existing Contact", ["existing@example.com"], "Existing Co", "Existing note", ExternalUid: "people/existing-contact"),
            CancellationToken.None);
        await client.DeleteContactAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            "people/existing-contact",
            CancellationToken.None);

        Assert.Equal("people/new-contact", createdId);
        Assert.Equal("people/existing-contact", updatedId);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("https://people.example.test/v1/people:createContact?personFields=names,emailAddresses,organizations,biographies,metadata", handler.Requests[0].Uri?.ToString());
        Assert.Contains("\"unstructuredName\":\"New Contact\"", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"new@example.com\"", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Equal("https://people.example.test/v1/people/existing-contact?personFields=names,emailAddresses,organizations,biographies,metadata", handler.Requests[1].Uri?.ToString());
        Assert.Equal(HttpMethod.Patch, handler.Requests[2].Method);
        Assert.Equal("https://people.example.test/v1/people/existing-contact:updateContact?updatePersonFields=names,emailAddresses,organizations,biographies&personFields=names,emailAddresses,organizations,biographies,metadata", handler.Requests[2].Uri?.ToString());
        Assert.Contains("\"etag\":\"old-etag\"", handler.Requests[2].Body, StringComparison.Ordinal);
        Assert.Contains("\"unstructuredName\":\"Existing Contact\"", handler.Requests[2].Body, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Delete, handler.Requests[3].Method);
        Assert.Equal("https://people.example.test/v1/people/existing-contact:deleteContact", handler.Requests[3].Uri?.ToString());
    }

    [Fact]
    public async Task Gmail_http_contact_photo_download_uses_photo_url_and_oauth()
    {
        var handler = new CapturingBinaryHttpHandler([1, 2, 3, 4], "image/png");
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            peopleBaseUri: new Uri("https://people.example.test/v1/"));

        var photo = await client.DownloadContactPhotoAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new Contact(
                "people/c123",
                "Maya Chen",
                ["maya@example.com"],
                ExternalUid: "people/c123",
                PhotoUri: "https://people.example.test/photo/maya.png"),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://people.example.test/photo/maya.png", request.Uri?.ToString());
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal("gmail-token", request.AuthorizationParameter);
        Assert.Equal([1, 2, 3, 4], photo.Bytes);
        Assert.Equal("image/png", photo.ContentType);
    }

    [Fact]
    public async Task Gmail_http_calendar_sync_result_captures_next_sync_token_after_complete_readback()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "nextSyncToken": "gmail-calendar-sync-token",
              "items": [
                {
                  "id": "gmail-provider-sync-token",
                  "summary": "Gmail sync token review",
                  "start": { "dateTime": "2026-06-01T09:00:00Z" },
                  "end": { "dateTime": "2026-06-01T10:00:00Z" }
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            calendarBaseUri: new Uri("https://calendar.example.test/calendar/v3/"));

        var result = await client.ListCalendarEventSyncResultAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 25),
            CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal("gmail-calendar-sync-token", result.ProviderSyncCursor);
        Assert.Equal("google-calendar-nextSyncToken", result.ProviderSyncCursorKind);
        Assert.Equal("gmail-provider-sync-token", Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Gmail_http_calendar_sync_result_replays_sync_token_and_surfaces_cancelled_tombstone()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "nextSyncToken": "gmail-calendar-next-token",
              "items": [
                {
                  "id": "gmail-deleted-event",
                  "status": "cancelled"
                },
                {
                  "id": "gmail-active-event",
                  "summary": "Active after replay",
                  "start": { "dateTime": "2026-06-01T09:00:00Z" },
                  "end": { "dateTime": "2026-06-01T10:00:00Z" }
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            calendarBaseUri: new Uri("https://calendar.example.test/calendar/v3/"));

        var result = await client.ListCalendarEventSyncResultAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 25,
                CalendarSyncToken: "old-calendar-token"),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        var query = request.Uri?.Query ?? string.Empty;
        Assert.Contains("syncToken=old-calendar-token", query, StringComparison.Ordinal);
        Assert.DoesNotContain("timeMin=", query, StringComparison.Ordinal);
        Assert.DoesNotContain("timeMax=", query, StringComparison.Ordinal);
        Assert.DoesNotContain("showDeleted=false", query, StringComparison.Ordinal);
        Assert.True(result.IsComplete);
        Assert.Equal("gmail-calendar-next-token", result.ProviderSyncCursor);
        Assert.Equal(["gmail-deleted-event"], result.DeletedProviderIds);
        Assert.Equal("gmail-active-event", Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Gmail_http_contacts_sync_result_requests_and_captures_next_sync_token()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "nextSyncToken": "gmail-people-sync-token",
              "connections": [
                {
                  "resourceName": "people/sync-token",
                  "names": [
                    { "displayName": "Sync Token Contact" }
                  ],
                  "emailAddresses": [
                    { "value": "sync-token@example.com" }
                  ],
                  "metadata": {
                    "deleted": false
                  }
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            peopleBaseUri: new Uri("https://people.example.test/v1/"));

        var result = await client.ListContactSyncResultAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 25),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Contains("requestSyncToken=true", request.Uri?.Query, StringComparison.Ordinal);
        Assert.True(result.IsComplete);
        Assert.Equal("gmail-people-sync-token", result.ProviderSyncCursor);
        Assert.Equal("google-people-nextSyncToken", result.ProviderSyncCursorKind);
        Assert.Equal("people/sync-token", Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Gmail_http_contacts_sync_result_replays_sync_token_and_surfaces_deleted_people()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "nextSyncToken": "gmail-people-next-token",
              "connections": [
                {
                  "resourceName": "people/deleted",
                  "metadata": {
                    "deleted": true
                  }
                },
                {
                  "resourceName": "people/active",
                  "names": [
                    { "displayName": "Active Contact" }
                  ],
                  "emailAddresses": [
                    { "value": "active@example.com" }
                  ],
                  "metadata": {
                    "deleted": false
                  }
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            peopleBaseUri: new Uri("https://people.example.test/v1/"));

        var result = await client.ListContactSyncResultAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 25,
                ContactsSyncToken: "old-people-token"),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        var query = request.Uri?.Query ?? string.Empty;
        Assert.Contains("syncToken=old-people-token", query, StringComparison.Ordinal);
        Assert.Contains("requestSyncToken=true", query, StringComparison.Ordinal);
        Assert.True(result.IsComplete);
        Assert.Equal("gmail-people-next-token", result.ProviderSyncCursor);
        Assert.Equal(["people/deleted"], result.DeletedProviderIds);
        Assert.Equal("people/active", Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Graph_http_contacts_readback_maps_provider_contacts_to_contacts()
    {
        var handler = new CapturingJsonHttpHandler("""
            {
              "value": [
                {
                  "id": "graph-contact-1",
                  "displayName": "Ops Desk",
                  "emailAddresses": [
                    { "name": "Ops Desk", "address": "ops@example.com" },
                    { "address": "ops.alt@example.com" }
                  ],
                  "companyName": "Operations",
                  "personalNotes": "Provider sync owner."
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var contacts = await client.ListContactsAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 25),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.StartsWith("https://graph.example.test/v1.0/me/contacts?", request.Uri?.ToString(), StringComparison.Ordinal);
        Assert.Contains("$top=25", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("$select=id,displayName,emailAddresses,companyName,personalNotes", request.Uri?.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal("graph-token", request.AuthorizationParameter);
        var contact = Assert.Single(contacts);
        Assert.Equal("graph-contact-1", contact.Id);
        Assert.Equal("Ops Desk", contact.DisplayName);
        Assert.Equal(["ops@example.com", "ops.alt@example.com"], contact.EmailAddresses);
        Assert.Equal("Operations", contact.Organization);
        Assert.Equal("Provider sync owner.", contact.Notes);
        Assert.Equal("graph-contact-1", contact.ExternalUid);
    }

    [Fact]
    public async Task Graph_http_contact_writeback_creates_updates_and_deletes_contacts()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "id": "graph-new-contact"
            }
            """,
            """
            {
              "id": "graph-existing-contact"
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var createdId = await client.UpsertContactAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new Contact("local-new", "New Graph Contact", ["new.graph@example.com"], "Graph Co", "Graph note"),
            CancellationToken.None);
        var updatedId = await client.UpsertContactAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new Contact("local-existing", "Existing Graph Contact", ["existing.graph@example.com"], "Graph Existing Co", "Graph existing note", ExternalUid: "graph-existing-contact"),
            CancellationToken.None);
        await client.DeleteContactAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            "graph-existing-contact",
            CancellationToken.None);

        Assert.Equal("graph-new-contact", createdId);
        Assert.Equal("graph-existing-contact", updatedId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("https://graph.example.test/v1.0/me/contacts", handler.Requests[0].Uri?.ToString());
        Assert.Contains("\"givenName\":\"New Graph Contact\"", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"address\":\"new.graph@example.com\"", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Patch, handler.Requests[1].Method);
        Assert.Equal("https://graph.example.test/v1.0/me/contacts/graph-existing-contact", handler.Requests[1].Uri?.ToString());
        Assert.Contains("\"givenName\":\"Existing Graph Contact\"", handler.Requests[1].Body, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Delete, handler.Requests[2].Method);
        Assert.Equal("https://graph.example.test/v1.0/me/contacts/graph-existing-contact", handler.Requests[2].Uri?.ToString());
    }

    [Fact]
    public async Task Graph_http_contact_photo_download_uses_contact_photo_value_endpoint()
    {
        var handler = new CapturingBinaryHttpHandler([5, 6, 7], "image/jpeg");
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var photo = await client.DownloadContactPhotoAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new Contact(
                "graph-contact-1",
                "Ops Desk",
                ["ops@example.com"],
                ExternalUid: "graph-contact-1"),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://graph.example.test/v1.0/me/contacts/graph-contact-1/photo/$value", request.Uri?.ToString());
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal("graph-token", request.AuthorizationParameter);
        Assert.Equal([5, 6, 7], photo.Bytes);
        Assert.Equal("image/jpeg", photo.ContentType);
    }

    [Fact]
    public async Task Graph_http_contact_writeback_creates_new_contacts_in_selected_contact_folder()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "id": "graph-new-folder-contact"
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var createdId = await client.UpsertContactAsync(
            new GraphAccountSettings(
                "graph",
                "Graph",
                "reader@outlook.com",
                "secret",
                ContactFolderId: "folder-executive"),
            "graph-token",
            new Contact("local-new", "New Folder Contact", ["new.folder@example.com"]),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("graph-new-folder-contact", createdId);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://graph.example.test/v1.0/me/contactFolders/folder-executive/contacts", request.Uri?.ToString());
        Assert.Contains("\"address\":\"new.folder@example.com\"", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_http_contact_folder_list_uses_graph_contact_folders_endpoint()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "value": [
                { "id": "folder-executive", "displayName": "Executive Contacts" },
                { "id": "folder-vendors", "displayName": "Vendors" }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var folders = await client.ListContactFoldersAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://graph.example.test/v1.0/me/contactFolders?$top=100&$select=id,displayName", request.Uri?.ToString());
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal("graph-token", request.AuthorizationParameter);
        Assert.Equal(["Executive Contacts", "Vendors"], folders.Select(folder => folder.DisplayName).ToArray());
    }

    [Fact]
    public async Task Graph_http_contact_sync_result_uses_selected_contact_folder_without_folder_discovery()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "@odata.deltaLink": "https://graph.example.test/v1.0/me/contactFolders/folder-executive/contacts/delta?$deltatoken=contacts-exec",
              "value": [
                {
                  "id": "graph-executive-contact",
                  "displayName": "Executive Contact",
                  "emailAddresses": [
                    { "address": "executive@example.com" }
                  ]
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var result = await client.ListContactSyncResultAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                ContactFolderId: "folder-executive"),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(
            "https://graph.example.test/v1.0/me/contactFolders/folder-executive/contacts/delta?$select=id,displayName,emailAddresses,companyName,personalNotes",
            request.Uri?.ToString());
        Assert.Equal("Executive Contact", Assert.Single(result.Items).DisplayName);
        Assert.Contains("folder-executive", result.ProviderSyncCursor, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_http_contacts_sync_result_discovers_contact_folders_and_stores_folder_delta_links()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "value": [
                { "id": "folder-a", "displayName": "Contacts" }
              ]
            }
            """,
            """
            {
              "@odata.deltaLink": "https://graph.example.test/v1.0/me/contactFolders/folder-a/contacts/delta?$deltatoken=contacts-a",
              "value": [
                {
                  "id": "graph-contact-a",
                  "displayName": "Graph Delta Contact",
                  "emailAddresses": [
                    { "address": "delta@example.com" }
                  ],
                  "companyName": "Delta Co"
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var result = await client.ListContactSyncResultAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 25),
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.StartsWith("https://graph.example.test/v1.0/me/contactFolders?", handler.Requests[0].Uri?.ToString(), StringComparison.Ordinal);
        Assert.Contains("$select=id,displayName", handler.Requests[0].Uri?.Query, StringComparison.Ordinal);
        Assert.Equal(
            "https://graph.example.test/v1.0/me/contactFolders/folder-a/contacts/delta?$select=id,displayName,emailAddresses,companyName,personalNotes",
            handler.Requests[1].Uri?.ToString());
        Assert.True(result.IsComplete);
        Assert.Equal("graph-contact-folder-deltaLinks", result.ProviderSyncCursorKind);
        Assert.Contains("folder-a", result.ProviderSyncCursor, StringComparison.Ordinal);
        Assert.Contains("contacts-a", result.ProviderSyncCursor, StringComparison.Ordinal);
        var contact = Assert.Single(result.Items);
        Assert.Equal("graph-contact-a", contact.Id);
        Assert.Equal("Graph Delta Contact", contact.DisplayName);
        Assert.Equal(["delta@example.com"], contact.EmailAddresses);
        Assert.Equal("Delta Co", contact.Organization);
        Assert.Equal("graph-contact-a", contact.ExternalUid);
    }

    [Fact]
    public async Task Graph_http_contacts_sync_result_replays_folder_delta_links_and_surfaces_deleted_contacts()
    {
        var oldCursor = GraphContactDeltaCursorJson(
            "folder-a",
            "https://graph.example.test/v1.0/me/contactFolders/folder-a/contacts/delta?$deltatoken=contacts-old");
        var handler = new CapturingJsonHttpHandler("""
            {
              "@odata.deltaLink": "https://graph.example.test/v1.0/me/contactFolders/folder-a/contacts/delta?$deltatoken=contacts-new",
              "value": [
                {
                  "id": "graph-contact-removed",
                  "@removed": { "reason": "deleted" }
                },
                {
                  "id": "graph-contact-active",
                  "displayName": "Active Graph Contact",
                  "emailAddresses": [
                    { "address": "active.graph@example.com" }
                  ]
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var result = await client.ListContactSyncResultAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 25,
                ContactsDeltaLink: oldCursor),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://graph.example.test/v1.0/me/contactFolders/folder-a/contacts/delta?$deltatoken=contacts-old", request.Uri?.ToString());
        Assert.True(result.IsComplete);
        Assert.Equal("graph-contact-folder-deltaLinks", result.ProviderSyncCursorKind);
        Assert.Contains("contacts-new", result.ProviderSyncCursor, StringComparison.Ordinal);
        Assert.Equal(["graph-contact-removed"], result.DeletedProviderIds);
        Assert.Equal("graph-contact-active", Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Gmail_http_calendar_readback_follows_next_page_until_event_limit()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "nextPageToken": "calendar-next",
              "items": [
                {
                  "id": "gmail-page-1",
                  "summary": "Gmail page one",
                  "start": { "dateTime": "2026-06-01T09:00:00Z" },
                  "end": { "dateTime": "2026-06-01T10:00:00Z" }
                }
              ]
            }
            """,
            """
            {
              "items": [
                {
                  "id": "gmail-page-2",
                  "summary": "Gmail page two",
                  "start": { "dateTime": "2026-06-02T09:00:00Z" },
                  "end": { "dateTime": "2026-06-02T10:00:00Z" }
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            calendarBaseUri: new Uri("https://calendar.example.test/calendar/v3/"));

        var events = await client.ListCalendarEventsAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 2),
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("maxResults=2", handler.Requests[0].Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("pageToken=calendar-next", handler.Requests[1].Uri?.Query, StringComparison.Ordinal);
        Assert.Equal(["gmail-page-1", "gmail-page-2"], events.Select(calendarEvent => calendarEvent.Id).ToArray());
    }

    [Fact]
    public async Task Gmail_http_contacts_readback_follows_next_page_until_contact_limit()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "nextPageToken": "people-next",
              "connections": [
                {
                  "resourceName": "people/page-1",
                  "names": [ { "displayName": "People Page One" } ],
                  "emailAddresses": [ { "value": "people1@example.com" } ],
                  "metadata": { "deleted": false }
                }
              ]
            }
            """,
            """
            {
              "connections": [
                {
                  "resourceName": "people/page-2",
                  "names": [ { "displayName": "People Page Two" } ],
                  "emailAddresses": [ { "value": "people2@example.com" } ],
                  "metadata": { "deleted": false }
                }
              ]
            }
            """);
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            peopleBaseUri: new Uri("https://people.example.test/v1/"));

        var contacts = await client.ListContactsAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            new GmailPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 2),
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("pageSize=2", handler.Requests[0].Uri?.Query, StringComparison.Ordinal);
        Assert.Contains("pageToken=people-next", handler.Requests[1].Uri?.Query, StringComparison.Ordinal);
        Assert.Equal(["people/page-1", "people/page-2"], contacts.Select(contact => contact.Id).ToArray());
    }

    [Fact]
    public async Task Graph_http_calendar_readback_follows_odata_next_link_until_event_limit()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "@odata.nextLink": "https://graph.example.test/v1.0/me/calendarView?$skiptoken=calendar-next",
              "value": [
                {
                  "id": "graph-page-1",
                  "subject": "Graph page one",
                  "start": { "dateTime": "2026-06-01T09:00:00", "timeZone": "UTC" },
                  "end": { "dateTime": "2026-06-01T10:00:00", "timeZone": "UTC" },
                  "isReminderOn": false,
                  "showAs": "busy"
                }
              ]
            }
            """,
            """
            {
              "value": [
                {
                  "id": "graph-page-2",
                  "subject": "Graph page two",
                  "start": { "dateTime": "2026-06-02T09:00:00", "timeZone": "UTC" },
                  "end": { "dateTime": "2026-06-02T10:00:00", "timeZone": "UTC" },
                  "isReminderOn": false,
                  "showAs": "busy"
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var events = await client.ListCalendarEventsAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxEvents: 2),
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("$top=2", handler.Requests[0].Uri?.Query, StringComparison.Ordinal);
        Assert.Equal("https://graph.example.test/v1.0/me/calendarView?$skiptoken=calendar-next", handler.Requests[1].Uri?.ToString());
        Assert.Equal(["graph-page-1", "graph-page-2"], events.Select(calendarEvent => calendarEvent.Id).ToArray());
    }

    [Fact]
    public async Task Graph_http_contacts_readback_follows_odata_next_link_until_contact_limit()
    {
        var handler = new CapturingJsonHttpHandler(
            """
            {
              "@odata.nextLink": "https://graph.example.test/v1.0/me/contacts?$skiptoken=contacts-next",
              "value": [
                {
                  "id": "graph-contact-page-1",
                  "displayName": "Graph Contact One",
                  "emailAddresses": [ { "address": "graph1@example.com" } ]
                }
              ]
            }
            """,
            """
            {
              "value": [
                {
                  "id": "graph-contact-page-2",
                  "displayName": "Graph Contact Two",
                  "emailAddresses": [ { "address": "graph2@example.com" } ]
                }
              ]
            }
            """);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));

        var contacts = await client.ListContactsAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            new GraphPimSyncOptions(
                DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
                MaxContacts: 2),
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("$top=2", handler.Requests[0].Uri?.Query, StringComparison.Ordinal);
        Assert.Equal("https://graph.example.test/v1.0/me/contacts?$skiptoken=contacts-next", handler.Requests[1].Uri?.ToString());
        Assert.Equal(["graph-contact-page-1", "graph-contact-page-2"], contacts.Select(contact => contact.Id).ToArray());
    }

    [Fact]
    public async Task Dav_http_writeback_puts_standards_shaped_calendar_publish_body()
    {
        var handler = new CapturingDavHttpHandler();
        var client = new DavHttpPersonalInformationClient(new HttpClient(handler));
        var settings = new DavAccountSettings(
            "reader@example.com",
            "DAV",
            new Uri("https://dav.example.com/cal/"),
            null,
            "tapal.dav.secret",
            MailAuthenticationKind.AppPassword);
        var calendarEvent = new CalendarEvent(
            "local-event-1",
            "provider-event-1",
            "Provider writeback review",
            DateTimeOffset.Parse("2026-06-01T13:00:00Z"),
            DateTimeOffset.Parse("2026-06-01T14:00:00Z"),
            "Board room",
            "host@example.com",
            ["reader@example.com", "maya@example.com"],
            RecurrenceRule: "FREQ=WEEKLY;COUNT=2",
            ReminderMinutesBefore: 15,
            TimeZoneId: "America/New_York",
            AvailabilityStatus: "Tentative",
            ReminderOffsetsMinutesBefore: [15, 60]);

        await client.PutCalendarEventAsync(settings, "secret", calendarEvent, CancellationToken.None);

        var body = handler.Body.Replace("\r\n ", string.Empty, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Put, handler.Method);
        Assert.Equal("https://dav.example.com/cal/local-event-1.ics", handler.RequestUri?.ToString());
        Assert.Equal("text/calendar", handler.ContentType);
        Assert.Contains("BEGIN:VCALENDAR", body, StringComparison.Ordinal);
        Assert.Contains("METHOD:PUBLISH", body, StringComparison.Ordinal);
        Assert.DoesNotContain("METHOD:REPLY", body, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VTIMEZONE", body, StringComparison.Ordinal);
        Assert.Contains("TZID:America/New_York", body, StringComparison.Ordinal);
        Assert.Contains("UID:provider-event-1", body, StringComparison.Ordinal);
        Assert.Contains("DTSTART;TZID=America/New_York:20260601T090000", body, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Provider writeback review", body, StringComparison.Ordinal);
        Assert.Contains("ORGANIZER:mailto:host@example.com", body, StringComparison.Ordinal);
        Assert.Contains("ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:reader@example.com", body, StringComparison.Ordinal);
        Assert.Contains("TRANSP:OPAQUE", body, StringComparison.Ordinal);
        Assert.Contains("STATUS:TENTATIVE", body, StringComparison.Ordinal);
        Assert.Contains("TRIGGER:-PT15M", body, StringComparison.Ordinal);
        Assert.Contains("TRIGGER:-PT60M", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gmail_http_calendar_writeback_posts_calendar_event_payload_and_delete()
    {
        var handler = new CapturingJsonHttpHandler();
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            calendarBaseUri: new Uri("https://calendar.example.test/calendar/v3/"));
        var calendarEvent = new CalendarEvent(
            "local-gmail-event",
            "tapal-gmail-event",
            "Gmail provider writeback",
            DateTimeOffset.Parse("2026-06-01T13:00:00Z"),
            DateTimeOffset.Parse("2026-06-01T14:00:00Z"),
            "Board room",
            "host@example.com",
            ["reader@example.com", "maya@example.com"],
            RecurrenceRule: "FREQ=WEEKLY;BYDAY=MO,WE;COUNT=4",
            ReminderMinutesBefore: 15,
            TimeZoneId: "America/New_York",
            AvailabilityStatus: "Free",
            ReminderOffsetsMinutesBefore: [15, 60]);

        var providerId = await client.UpsertCalendarEventAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            calendarEvent,
            CancellationToken.None);

        Assert.Equal("provider-created", providerId);
        var create = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Equal("https://calendar.example.test/calendar/v3/calendars/primary/events?sendUpdates=none", create.Uri?.ToString());
        Assert.Equal("Bearer", create.AuthorizationScheme);
        Assert.Equal("gmail-token", create.AuthorizationParameter);
        using (var document = JsonDocument.Parse(create.Body))
        {
            var root = document.RootElement;
            Assert.Equal("Gmail provider writeback", root.GetProperty("summary").GetString());
            Assert.Equal("Board room", root.GetProperty("location").GetString());
            Assert.Equal("2026-06-01T09:00:00", root.GetProperty("start").GetProperty("dateTime").GetString());
            Assert.Equal("America/New_York", root.GetProperty("start").GetProperty("timeZone").GetString());
            Assert.Equal("2026-06-01T10:00:00", root.GetProperty("end").GetProperty("dateTime").GetString());
            Assert.Equal("RRULE:FREQ=WEEKLY;BYDAY=MO,WE;COUNT=4", root.GetProperty("recurrence")[0].GetString());
            Assert.Equal("reader@example.com", root.GetProperty("attendees")[0].GetProperty("email").GetString());
            Assert.Equal("maya@example.com", root.GetProperty("attendees")[1].GetProperty("email").GetString());
            Assert.Equal("transparent", root.GetProperty("transparency").GetString());
            Assert.False(root.GetProperty("reminders").GetProperty("useDefault").GetBoolean());
            Assert.Equal(15, root.GetProperty("reminders").GetProperty("overrides")[0].GetProperty("minutes").GetInt32());
            Assert.Equal("popup", root.GetProperty("reminders").GetProperty("overrides")[0].GetProperty("method").GetString());
            Assert.Equal(60, root.GetProperty("reminders").GetProperty("overrides")[1].GetProperty("minutes").GetInt32());
        }

        await client.DeleteCalendarEventAsync(
            new GmailAccountSettings("gmail", "Gmail", "reader@gmail.com", "secret"),
            "gmail-token",
            "provider-gmail-event",
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        var delete = handler.Requests[1];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Equal("https://calendar.example.test/calendar/v3/calendars/primary/events/provider-gmail-event?sendUpdates=none", delete.Uri?.ToString());
    }

    [Fact]
    public async Task Graph_http_calendar_writeback_posts_event_payload_and_delete()
    {
        var handler = new CapturingJsonHttpHandler();
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.example.test/v1.0/"));
        var calendarEvent = new CalendarEvent(
            "local-graph-event",
            "tapal-graph-event",
            "Graph provider writeback",
            DateTimeOffset.Parse("2026-06-01T13:00:00Z"),
            DateTimeOffset.Parse("2026-06-01T14:00:00Z"),
            "Board room",
            "host@example.com",
            ["reader@example.com", "maya@example.com"],
            RecurrenceRule: "FREQ=WEEKLY;BYDAY=MO,WE;COUNT=4",
            ReminderMinutesBefore: 15,
            TimeZoneId: "America/New_York",
            AvailabilityStatus: "Tentative",
            ReminderOffsetsMinutesBefore: [15, 60]);

        var providerId = await client.UpsertCalendarEventAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            calendarEvent,
            CancellationToken.None);

        Assert.Equal("provider-created", providerId);
        var create = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Equal("https://graph.example.test/v1.0/me/events", create.Uri?.ToString());
        Assert.Equal("Bearer", create.AuthorizationScheme);
        Assert.Equal("graph-token", create.AuthorizationParameter);
        using (var document = JsonDocument.Parse(create.Body))
        {
            var root = document.RootElement;
            Assert.Equal("Graph provider writeback", root.GetProperty("subject").GetString());
            Assert.Equal("2026-06-01T09:00:00", root.GetProperty("start").GetProperty("dateTime").GetString());
            Assert.Equal("Eastern Standard Time", root.GetProperty("start").GetProperty("timeZone").GetString());
            Assert.Equal("2026-06-01T10:00:00", root.GetProperty("end").GetProperty("dateTime").GetString());
            Assert.Equal("Board room", root.GetProperty("location").GetProperty("displayName").GetString());
            Assert.Equal("reader@example.com", root.GetProperty("attendees")[0].GetProperty("emailAddress").GetProperty("address").GetString());
            Assert.Equal("maya@example.com", root.GetProperty("attendees")[1].GetProperty("emailAddress").GetProperty("address").GetString());
            Assert.True(root.GetProperty("isReminderOn").GetBoolean());
            Assert.Equal(15, root.GetProperty("reminderMinutesBeforeStart").GetInt32());
            Assert.Equal("tentative", root.GetProperty("showAs").GetString());
            Assert.Equal("weekly", root.GetProperty("recurrence").GetProperty("pattern").GetProperty("type").GetString());
            Assert.Equal("monday", root.GetProperty("recurrence").GetProperty("pattern").GetProperty("daysOfWeek")[0].GetString());
            Assert.Equal("wednesday", root.GetProperty("recurrence").GetProperty("pattern").GetProperty("daysOfWeek")[1].GetString());
            Assert.Equal("numbered", root.GetProperty("recurrence").GetProperty("range").GetProperty("type").GetString());
            Assert.Equal(4, root.GetProperty("recurrence").GetProperty("range").GetProperty("numberOfOccurrences").GetInt32());
            Assert.Equal("tapal-graph-event", root.GetProperty("transactionId").GetString());
        }

        await client.DeleteCalendarEventAsync(
            new GraphAccountSettings("graph", "Graph", "reader@outlook.com", "secret"),
            "graph-token",
            "provider-graph-event",
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        var delete = handler.Requests[1];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Equal("https://graph.example.test/v1.0/me/events/provider-graph-event", delete.Uri?.ToString());
    }

    private sealed class PimFixture : IDisposable
    {
        private PimFixture(string root, SqliteLocalMailStore store, InMemorySecretStore secretStore)
        {
            Root = root;
            Store = store;
            SecretStore = secretStore;
        }

        public string Root { get; }

        public SqliteLocalMailStore Store { get; }

        public InMemorySecretStore SecretStore { get; }

        public static PimFixture Create(string secretName)
        {
            var root = Directory.CreateTempSubdirectory("tapal-pim-tests-").FullName;
            var secretStore = new InMemorySecretStore();
            secretStore.SaveAsync(secretName, "secret", CancellationToken.None).GetAwaiter().GetResult();
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(root, "tapal.db"),
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                secretStore);
            return new PimFixture(root, store, secretStore);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeDavClient : IDavPersonalInformationClient
    {
        public Task<IReadOnlyList<DavCalendarObject>> ListCalendarObjectsAsync(
            DavAccountSettings settings,
            string secret,
            DavSyncOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DavCalendarObject>>(
                [
                    new DavCalendarObject(
                        "event.ics",
                        """
                        BEGIN:VCALENDAR
                        METHOD:PUBLISH
                        BEGIN:VEVENT
                        UID:dav-review
                        SUMMARY:Review DAV import
                        DTSTART:20260523T090000Z
                        DTEND:20260523T100000Z
                        ORGANIZER:mailto:maya@example.com
                        ATTENDEE:mailto:reader@example.com
                        END:VEVENT
                        END:VCALENDAR
                        """)
                ]);

        public Task<IReadOnlyList<DavAddressBookObject>> ListAddressBookObjectsAsync(
            DavAccountSettings settings,
            string secret,
            DavSyncOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DavAddressBookObject>>(
                [
                    new DavAddressBookObject(
                        "maya.vcf",
                        """
                        BEGIN:VCARD
                        VERSION:3.0
                        UID:maya
                        FN:Maya Chen
                        EMAIL:maya@example.com
                        END:VCARD
                        """)
                ]);

        public Task PutCalendarEventAsync(
            DavAccountSettings settings,
            string secret,
            CalendarEvent eventToSave,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteCalendarEventAsync(
            DavAccountSettings settings,
            string secret,
            string eventId,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class CapturingDavHttpHandler : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }

        public Uri? RequestUri { get; private set; }

        public string? ContentType { get; private set; }

        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestUri = request.RequestUri;
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            Body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(string.Empty)
            };
        }
    }

    private sealed class CapturingJsonHttpHandler : HttpMessageHandler
    {
        private readonly Queue<string> responseBodies;

        public CapturingJsonHttpHandler(params string[] responseBodies)
        {
            this.responseBodies = new Queue<string>(responseBodies);
        }

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                request.Content?.Headers.ContentType?.MediaType,
                request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(
                request.Method == HttpMethod.Delete
                    ? HttpStatusCode.NoContent
                    : HttpStatusCode.OK)
            {
                Content = new StringContent(
                    responseBodies.Count == 0
                        ? "{\"id\":\"provider-created\"}"
                        : responseBodies.Dequeue(),
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private sealed class CapturingBinaryHttpHandler : HttpMessageHandler
    {
        private readonly byte[] responseBytes;
        private readonly string contentType;

        public CapturingBinaryHttpHandler(byte[] responseBytes, string contentType)
        {
            this.responseBytes = responseBytes;
            this.contentType = contentType;
        }

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                request.Content?.Headers.ContentType?.MediaType,
                request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken)));

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(responseBytes)
            };
            response.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            return response;
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? Uri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        string? ContentType,
        string Body);

    private sealed class FakeGmailPimClient : IGmailPersonalInformationStateClient
    {
        public List<string> DeletedEventIds { get; } = [];

        public List<string> DeletedContactIds { get; } = [];

        public GmailPimSyncOptions? LastCalendarOptions { get; private set; }

        public GmailPimSyncOptions? LastContactOptions { get; private set; }

        public Contact? LastUpsertedContact { get; private set; }

        public GmailPimReadResult<CalendarEvent>? CalendarResult { get; init; }

        public GmailPimReadResult<Contact>? ContactResult { get; init; }

        public Task<IReadOnlyList<CalendarEvent>> ListCalendarEventsAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailPimSyncOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CalendarEvent>>((CalendarResult?.Items ?? [NativeEvent("gmail-native", "Gmail native planning")]).ToArray());

        public Task<GmailPimReadResult<CalendarEvent>> ListCalendarEventSyncResultAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailPimSyncOptions options,
            CancellationToken cancellationToken)
        {
            LastCalendarOptions = options;
            return Task.FromResult(CalendarResult ?? new GmailPimReadResult<CalendarEvent>(
                [NativeEvent("gmail-native", "Gmail native planning")],
                "gmail-calendar-sync-token",
                "google-calendar-nextSyncToken",
                true));
        }

        public Task<IReadOnlyList<Contact>> ListContactsAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailPimSyncOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Contact>>((ContactResult?.Items ?? [new Contact("gmail-native", "Gmail Native", ["gmail.native@example.com"])]).ToArray());

        public Task<GmailPimReadResult<Contact>> ListContactSyncResultAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailPimSyncOptions options,
            CancellationToken cancellationToken)
        {
            LastContactOptions = options;
            return Task.FromResult(ContactResult ?? new GmailPimReadResult<Contact>(
                [new Contact("gmail-native", "Gmail Native", ["gmail.native@example.com"])],
                "gmail-people-sync-token",
                "google-people-nextSyncToken",
                true));
        }

        public Task<string?> UpsertCalendarEventAsync(
            GmailAccountSettings settings,
            string accessToken,
            CalendarEvent calendarEvent,
            CancellationToken cancellationToken) =>
            Task.FromResult<string?>("gmail-provider-created");

        public Task DeleteCalendarEventAsync(
            GmailAccountSettings settings,
            string accessToken,
            string eventId,
            CancellationToken cancellationToken)
        {
            DeletedEventIds.Add(eventId);
            return Task.CompletedTask;
        }

        public Task<string?> UpsertContactAsync(
            GmailAccountSettings settings,
            string accessToken,
            Contact contact,
            CancellationToken cancellationToken)
        {
            LastUpsertedContact = contact;
            return Task.FromResult<string?>("people/gmail-provider-created");
        }

        public Task DeleteContactAsync(
            GmailAccountSettings settings,
            string accessToken,
            string contactId,
            CancellationToken cancellationToken)
        {
            DeletedContactIds.Add(contactId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeGraphPimClient : IGraphPersonalInformationStateClient
    {
        public List<string> DeletedEventIds { get; } = [];

        public List<string> DeletedContactIds { get; } = [];

        public GraphPimSyncOptions? LastCalendarOptions { get; private set; }

        public GraphPimSyncOptions? LastContactOptions { get; private set; }

        public Contact? LastUpsertedContact { get; private set; }

        public GraphPimReadResult<CalendarEvent>? CalendarResult { get; init; }

        public GraphPimReadResult<Contact>? ContactResult { get; init; }

        public Task<IReadOnlyList<CalendarEvent>> ListCalendarEventsAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphPimSyncOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CalendarEvent>>((CalendarResult?.Items ?? [NativeEvent("graph-native", "Graph native sync")]).ToArray());

        public Task<GraphPimReadResult<CalendarEvent>> ListCalendarEventSyncResultAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphPimSyncOptions options,
            CancellationToken cancellationToken)
        {
            LastCalendarOptions = options;
            return Task.FromResult(CalendarResult ?? new GraphPimReadResult<CalendarEvent>(
                [NativeEvent("graph-native", "Graph native sync")],
                "graph-calendar-delta-link",
                "graph-odata-deltaLink",
                true));
        }

        public Task<IReadOnlyList<Contact>> ListContactsAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphPimSyncOptions options,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Contact>>((ContactResult?.Items ?? [new Contact("graph-native", "Graph Native", ["graph.native@example.com"])]).ToArray());

        public Task<GraphPimReadResult<Contact>> ListContactSyncResultAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphPimSyncOptions options,
            CancellationToken cancellationToken)
        {
            LastContactOptions = options;
            return Task.FromResult(ContactResult ?? new GraphPimReadResult<Contact>(
                [new Contact("graph-native", "Graph Native", ["graph.native@example.com"])],
                GraphContactDeltaCursorJson("default", "graph-contacts-delta-link"),
                "graph-contact-folder-deltaLinks",
                true));
        }

        public Task<string?> UpsertCalendarEventAsync(
            GraphAccountSettings settings,
            string accessToken,
            CalendarEvent calendarEvent,
            CancellationToken cancellationToken) =>
            Task.FromResult<string?>("graph-provider-created");

        public Task DeleteCalendarEventAsync(
            GraphAccountSettings settings,
            string accessToken,
            string eventId,
            CancellationToken cancellationToken)
        {
            DeletedEventIds.Add(eventId);
            return Task.CompletedTask;
        }

        public Task<string?> UpsertContactAsync(
            GraphAccountSettings settings,
            string accessToken,
            Contact contact,
            CancellationToken cancellationToken)
        {
            LastUpsertedContact = contact;
            return Task.FromResult<string?>("graph-provider-created-contact");
        }

        public Task DeleteContactAsync(
            GraphAccountSettings settings,
            string accessToken,
            string contactId,
            CancellationToken cancellationToken)
        {
            DeletedContactIds.Add(contactId);
            return Task.CompletedTask;
        }
    }

    private static CalendarEvent NativeEvent(string id, string summary) =>
        new(
            id,
            id,
            summary,
            DateTimeOffset.Parse("2026-05-24T09:00:00Z"),
            DateTimeOffset.Parse("2026-05-24T10:00:00Z"),
            "Video",
            "organizer@example.com",
            ["reader@example.com"]);

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string SyncCheckpointJson(
        string resource,
        string cursor,
        string cursorKind,
        DateTimeOffset timestamp,
        string provider = "gmail") =>
        JsonSerializer.Serialize(new
        {
            Provider = provider,
            Resource = resource,
            Mode = "full-readback",
            StartsAfterUtc = timestamp.AddDays(-7),
            EndsBeforeUtc = timestamp.AddDays(7),
            MaxItems = 1000,
            ImportedCount = 1,
            DeletedCount = 0,
            ProviderSyncCursor = cursor,
            ProviderSyncCursorKind = cursorKind,
            IsComplete = true,
            CompletedAtUtc = timestamp
        });

    private static string GraphContactDeltaCursorJson(string folderId, string deltaLink) =>
        JsonSerializer.Serialize(new
        {
            Folders = new Dictionary<string, string>
            {
                [folderId] = deltaLink
            }
        });
}
