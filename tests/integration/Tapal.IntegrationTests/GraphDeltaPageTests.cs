using System.Net;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Graph;

namespace Tapal.IntegrationTests;

public sealed class GraphDeltaPageTests
{
    private const string BaseUrl = "https://graph.example.test/v1.0/";
    private static readonly GraphAccountSettings Settings = new(
        "graph", "Graph", "reader@example.test", "graph-secret", ContactFolderId: "folder-a");

    private const string InitialContactDeltaLink =
        BaseUrl + "me/contactFolders/folder-a/contacts/delta?$select=id,displayName,emailAddresses,companyName,personalNotes";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Terminal_delta_page_returns_every_record_before_advancing_cursor(bool contacts, bool precedingPage)
    {
        var startLink = StartLink(contacts);
        var nextLink = Link(contacts, "next");
        var newLink = Link(contacts, "new");
        using var handler = new ScriptedGraphHandler();
        if (precedingPage)
        {
            handler.Add(startLink, Page(contacts, ["prefix"], nextLink: nextLink));
        }

        handler.Add(precedingPage ? nextLink : startLink,
            Page(contacts, ["a", "b"], deltaLink: newLink, removed: ["gone"]));
        using var http = new HttpClient(handler);
        var client = new GraphHttpMailClient(http, new Uri(BaseUrl));

        var result = await ReadAsync(client, contacts, precedingPage ? 2 : 1);

        Assert.Equal(precedingPage ? ["prefix", "a", "b"] : ["a", "b"], result.Ids);
        Assert.Equal(["gone"], result.DeletedIds);
        Assert.True(result.IsComplete);
        Assert.Equal(contacts ? ContactCursor(newLink) : newLink, result.Cursor);
        Assert.Equal(contacts ? "graph-contact-folder-deltaLinks" : "graph-odata-deltaLink", result.CursorKind);
        handler.AssertFinished();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nonterminal_page_is_returned_whole_and_budget_stops_the_next_request(bool contacts)
    {
        using var handler = new ScriptedGraphHandler();
        handler.Add(StartLink(contacts),
            Page(contacts, ["a", "b"], nextLink: Link(contacts, "unrequested"), removed: ["gone"]));
        using var http = new HttpClient(handler);
        var client = new GraphHttpMailClient(http, new Uri(BaseUrl));

        var result = await ReadAsync(client, contacts, 1);

        Assert.Equal(["a", "b"], result.Ids);
        Assert.Equal(["gone"], result.DeletedIds);
        Assert.False(result.IsComplete);
        // Selected-folder contacts do not replay legacy ContactsDeltaLink; neither nonterminal path emits a cursor.
        Assert.Null(result.Cursor);
        handler.AssertFinished();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminal_page_at_budget_keeps_tombstones_and_completes(bool contacts)
    {
        using var handler = new ScriptedGraphHandler();
        handler.Add(StartLink(contacts),
            Page(contacts, ["a"], deltaLink: Link(contacts, "new"), removed: ["gone", "gone"]));
        using var http = new HttpClient(handler);
        var client = new GraphHttpMailClient(http, new Uri(BaseUrl));

        var result = await ReadAsync(client, contacts, 1);

        Assert.Equal(["a"], result.Ids);
        Assert.Equal(["gone"], result.DeletedIds);
        Assert.True(result.IsComplete);
        handler.AssertFinished();
    }

    [Fact]
    public async Task Sync_persists_overflow_records_and_tombstones_before_reusing_terminal_checkpoints()
    {
        using var fixture = new StoreFixture();
        using var handler = new ScriptedGraphHandler();
        using var http = new HttpClient(handler);
        var service = new GraphPersonalInformationSyncService(
            new GraphHttpMailClient(http, new Uri(BaseUrl)), fixture.Store, fixture.Secrets);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.SyncAsync(Settings, Options(1), CancellationToken.None));

        Assert.Equal(0, handler.RequestCount);
        await AssertStoredIdsAsync(fixture.Store, []);
        Assert.Null(await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:calendar", CancellationToken.None));
        Assert.Null(await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:contacts", CancellationToken.None));
    }

    [Fact]
    public async Task Failed_followup_page_keeps_previous_persisted_checkpoints()
    {
        using var fixture = new StoreFixture();
        using var handler = new ScriptedGraphHandler();
        using var http = new HttpClient(handler);
        var service = new GraphPersonalInformationSyncService(
            new GraphHttpMailClient(http, new Uri(BaseUrl)), fixture.Store, fixture.Secrets);
        var now = DateTimeOffset.Parse("2026-06-01T10:00:00Z");
        await fixture.Store.UpsertCalendarEventsAsync(
            [
                new CalendarEvent(
                    "original",
                    "original",
                    "original",
                    DateTimeOffset.Parse("2026-06-01T09:00:00Z"),
                    DateTimeOffset.Parse("2026-06-01T10:00:00Z"),
                    null,
                    null,
                    [])
            ],
            CancellationToken.None);
        await fixture.Store.UpsertContactsAsync(
            [new Contact("original", "original", ["original@example.test"], ExternalUid: "original")],
            CancellationToken.None);
        var calendarBefore = new SyncCheckpoint(
            "graph",
            "pim:graph:calendar",
            JsonSerializer.Serialize(new { Provider = "graph", Resource = "calendar", ProviderSyncCursor = Link(false, "one"), IsComplete = true }),
            now);
        var contactsBefore = new SyncCheckpoint(
            "graph",
            "pim:graph:contacts",
            JsonSerializer.Serialize(new { Provider = "graph", Resource = "contacts", ProviderSyncCursor = ContactCursor(Link(true, "one")), IsComplete = true }),
            now);
        await fixture.Store.SaveSyncCheckpointAsync(calendarBefore, CancellationToken.None);
        await fixture.Store.SaveSyncCheckpointAsync(contactsBefore, CancellationToken.None);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.SyncAsync(Settings, Options(2), CancellationToken.None));

        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(calendarBefore, await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:calendar", CancellationToken.None));
        Assert.Equal(contactsBefore, await fixture.Store.ReadSyncCheckpointAsync("graph", "pim:graph:contacts", CancellationToken.None));
        await AssertStoredIdsAsync(fixture.Store, ["original"]);
    }

    private static async Task AssertStoredIdsAsync(SqliteLocalMailStore store, string[] expected)
    {
        var events = await store.ListCalendarEventsAsync(new CalendarEventQuery(null, null, null), new PageRequest(0, 20), CancellationToken.None);
        var contacts = await store.ListContactsAsync(new ContactQuery(string.Empty, 20), new PageRequest(0, 20), CancellationToken.None);
        Assert.Equal(expected, events.Items.Select(item => item.ExternalUid).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(expected, contacts.Items.Select(item => item.ExternalUid).Order(StringComparer.Ordinal).ToArray());
    }

    private static GraphPimSyncOptions Options(int limit) => new(
        DateTimeOffset.Parse("2026-06-01T00:00:00Z"), DateTimeOffset.Parse("2026-06-08T00:00:00Z"),
        MaxEvents: limit, MaxContacts: limit, ContactFolderId: "folder-a");

    private static async Task<DeltaSnapshot> ReadAsync(GraphHttpMailClient client, bool contacts, int limit)
    {
        if (contacts)
        {
            var result = await client.ListContactSyncResultAsync(Settings, "token",
                Options(limit) with { ContactsDeltaLink = ContactCursor(Link(true, "old")) }, CancellationToken.None);
            return new(result.Items.Select(item => item.Id).ToArray(), result.DeletedProviderIds, result.ProviderSyncCursor,
                result.ProviderSyncCursorKind, result.IsComplete);
        }

        var events = await client.ListCalendarEventSyncResultAsync(Settings, "token",
            Options(limit) with { CalendarDeltaLink = Link(false, "old") }, CancellationToken.None);
        return new(events.Items.Select(item => item.Id).ToArray(), events.DeletedProviderIds, events.ProviderSyncCursor,
            events.ProviderSyncCursorKind, events.IsComplete);
    }

    private static string StartLink(bool contacts) =>
        contacts ? InitialContactDeltaLink : Link(false, "old");

    private static string Link(bool contacts, string token) =>
        BaseUrl + (contacts ? "me/contactFolders/folder-a/contacts/delta" : "me/calendarView/delta") + "?$deltatoken=" + token;

    private static string ContactCursor(string link) => JsonSerializer.Serialize(new { Folders = new Dictionary<string, string> { ["folder-a"] = link } });

    private static string Page(bool contacts, string[] ids, string? deltaLink = null, string? nextLink = null, string[]? removed = null)
    {
        var values = ids.Select(id => contacts
            ? (object)new { id, displayName = id, emailAddresses = new[] { new { address = id + "@example.test" } } }
            : new { id, subject = id, start = new { dateTime = "2026-06-01T09:00:00", timeZone = "UTC" }, end = new { dateTime = "2026-06-01T10:00:00", timeZone = "UTC" } }).ToList();
        values.AddRange((removed ?? []).Select(id => (object)new Dictionary<string, object> { ["id"] = id, ["@removed"] = new { reason = "deleted" } }));
        var page = new Dictionary<string, object> { ["value"] = values };
        if (deltaLink is not null) page["@odata.deltaLink"] = deltaLink;
        if (nextLink is not null) page["@odata.nextLink"] = nextLink;
        return JsonSerializer.Serialize(page);
    }

    private sealed record DeltaSnapshot(string[] Ids, IReadOnlyList<string>? DeletedIds, string? Cursor, string? CursorKind, bool IsComplete);

    private sealed class ScriptedGraphHandler : HttpMessageHandler
    {
        private readonly Queue<(string ExpectedUrl, string Body, HttpStatusCode Status)> responses = new();

        public int RequestCount { get; private set; }

        public void Add(string url, string body, HttpStatusCode status = HttpStatusCode.OK) => responses.Enqueue((url, body, status));

        public void AssertFinished() => Assert.Empty(responses);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            cancellationToken.ThrowIfCancellationRequested();
            Assert.NotEmpty(responses);
            var expected = responses.Dequeue();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (expected.ExpectedUrl.EndsWith('?')) Assert.StartsWith(expected.ExpectedUrl, request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            else Assert.Equal(expected.ExpectedUrl, request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(expected.Status)
            {
                RequestMessage = request,
                Content = new StringContent(expected.Body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("tapal-graph-delta-tests-").FullName;
        public InMemorySecretStore Secrets { get; } = new();
        public SqliteLocalMailStore Store { get; }

        public StoreFixture()
        {
            Secrets.SaveAsync("graph-secret", "token", CancellationToken.None).GetAwaiter().GetResult();
            Store = new SqliteLocalMailStore(new TapalStoreOptions(Path.Combine(root, "mail.db"), Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true), Secrets);
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
