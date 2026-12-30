using System.Net;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class CleaningUnsubscribeServiceTests
{
    [Fact]
    public async Task One_click_unsubscribe_posts_rfc8058_payload()
    {
        var handler = new RecordingHandler(HttpStatusCode.NoContent);
        var service = new CleaningUnsubscribeService(new HttpClient(handler));

        var result = await service.ExecuteOneClickAsync("https://unsubscribe.example.com/list", CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(204, result.StatusCode);
        Assert.Equal(HttpMethod.Post, handler.RequestMethod);
        Assert.Equal("https://unsubscribe.example.com/list", handler.RequestUri?.ToString());
        Assert.Equal("List-Unsubscribe=One-Click", handler.RequestBody);
    }

    [Fact]
    public async Task One_click_unsubscribe_reports_http_failure_and_rejects_unsafe_http()
    {
        var handler = new RecordingHandler(HttpStatusCode.ServiceUnavailable);
        var service = new CleaningUnsubscribeService(new HttpClient(handler));

        var failed = await service.ExecuteOneClickAsync("https://unsubscribe.example.com/list", CancellationToken.None);
        var unsafeHttp = await service.ExecuteOneClickAsync("http://unsubscribe.example.com/list", CancellationToken.None);

        Assert.False(failed.Succeeded);
        Assert.Equal(503, failed.StatusCode);
        Assert.Contains("503", failed.Detail, StringComparison.Ordinal);
        Assert.False(unsafeHttp.Succeeded);
        Assert.Null(unsafeHttp.StatusCode);
        Assert.Equal(1, handler.RequestCount);
    }

    // CA-CURRENT-05 (L1332): preview discovery classifies RFC 8058 one-click, mailto, and manual web
    // options with zero pre-approval network requests or page scraping.
    [Fact]
    public async Task Cleaning_scan_previews_rfc8058_mailto_and_web_unsubscribe_options_with_zero_network_activity()
    {
        var root = CreateCanonicalTempDirectory("tapal-unsub-ca05-");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                Path.Combine(platform.Paths.DataDirectory, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);
            await SeedAccountAndInboxAsync(store, "acct-ca05", "ca05@example.com");

            await SeedNewsletterAsync(
                store,
                "msg-one-click",
                "acct-ca05",
                "acct-ca05-inbox",
                "digest@list.example.com",
                "Digest One-Click",
                "List-ID: <oneclick.list.example.com>\r\n" +
                "List-Unsubscribe: <mailto:leave@list.example.com?subject=leave>, <https://unsub.example.com/oneclick?tok=secret-1>\r\n" +
                "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n");

            await SeedNewsletterAsync(
                store,
                "msg-mailto-and-web",
                "acct-ca05",
                "acct-ca05-inbox",
                "manual@news.example.org",
                "Newsletter Web Manual",
                "List-ID: <manual.news.example.org>\r\n" +
                "List-Unsubscribe: <mailto:stop@news.example.org?subject=Stop>, <https://news.example.org/unsubscribe-form?id=abc>\r\n");

            await SeedNewsletterAsync(
                store,
                "msg-http-and-invalid-post",
                "acct-ca05",
                "acct-ca05-inbox",
                "legacy@http-only.example.net",
                "Legacy HTTP Only",
                "List-ID: <legacy.http-only.example.net>\r\n" +
                "List-Unsubscribe: <http://http-only.example.net/unsub>\r\n" +
                "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n");

            var assistant = new CleaningAssistantService(store);
            var scan = await assistant.ScanAsync(
                new CleaningAssistantScanRequest(MaxMessages: 50, PageSize: 25, MaxRawHeaderReads: 25, MaxGroups: 20),
                CancellationToken.None);

            var oneClickGroup = Assert.Single(scan.Groups, g =>
                g.Kind == CleaningGroupKind.MailingList && g.Title == "List: oneclick.list.example.com");
            Assert.Contains(oneClickGroup.UnsubscribeOptions, o =>
                o.Kind == "One-click" &&
                o.Method == "POST List-Unsubscribe=One-Click" &&
                o.Target == "https://unsub.example.com/oneclick?tok=secret-1");
            Assert.Contains(oneClickGroup.UnsubscribeOptions, o =>
                o.Kind == "Mailto" &&
                o.Target == "mailto:leave@list.example.com?subject=leave");

            var manualGroup = Assert.Single(scan.Groups, g =>
                g.Kind == CleaningGroupKind.MailingList && g.Title == "List: manual.news.example.org");
            Assert.DoesNotContain(manualGroup.UnsubscribeOptions, o => o.Kind == "One-click");
            Assert.Contains(manualGroup.UnsubscribeOptions, o => o.Kind == "Mailto");
            Assert.Contains(manualGroup.UnsubscribeOptions, o =>
                o.Kind == "Web" && o.Method == "Open unsubscribe URL");

            var httpGroup = Assert.Single(scan.Groups, g =>
                g.Kind == CleaningGroupKind.MailingList && g.Title == "List: legacy.http-only.example.net");
            Assert.DoesNotContain(httpGroup.UnsubscribeOptions, o => o.Kind == "One-click");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    // CA-CURRENT-05 (L1332): transport enforces public HTTPS targets without userinfo, fragments,
    // loopback, or private/reserved IP literals before emitting any request.
    [Theory]
    [InlineData("")]
    [InlineData("not-a-uri")]
    [InlineData("http://unsubscribe.example.com/list")]
    [InlineData("mailto:unsubscribe@example.com")]
    [InlineData("https://user:pass@unsubscribe.example.com/list")]
    [InlineData("https://unsubscribe.example.com/list#fragment")]
    [InlineData("https://localhost/unsub")]
    [InlineData("https://127.0.0.1/unsub")]
    [InlineData("https://10.0.0.5/unsub")]
    [InlineData("https://172.16.0.10/unsub")]
    [InlineData("https://192.168.1.50/unsub")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://100.64.0.1/unsub")]
    [InlineData("https://[::1]/unsub")]
    [InlineData("https://[fd00::1]/unsub")]
    [InlineData("https://[fe80::1]/unsub")]
    public async Task One_click_unsubscribe_blocks_unsafe_or_nonpublic_targets_with_zero_network_requests(string target)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var service = new CleaningUnsubscribeService(new HttpClient(handler));

        var result = await service.ExecuteOneClickAsync(target, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(CleaningUnsubscribeOutcome.Rejected, result.Outcome);
        Assert.Null(result.StatusCode);
        Assert.Contains("Nothing was sent", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, handler.Requests.Count);
    }

    // CA-FINAL-07 (L1335): classify 2xx accepted, 4xx rejected, 3xx redirect/URI-change,
    // 5xx/408/429, network exceptions, timeouts, and cancellations truthfully.
    [Theory]
    [InlineData(HttpStatusCode.OK, CleaningUnsubscribeOutcome.Accepted, "accepted")]
    [InlineData(HttpStatusCode.Accepted, CleaningUnsubscribeOutcome.Accepted, "accepted")]
    [InlineData(HttpStatusCode.NoContent, CleaningUnsubscribeOutcome.Accepted, "accepted")]
    [InlineData(HttpStatusCode.BadRequest, CleaningUnsubscribeOutcome.Rejected, "rejected")]
    [InlineData(HttpStatusCode.Unauthorized, CleaningUnsubscribeOutcome.Rejected, "rejected")]
    [InlineData(HttpStatusCode.Forbidden, CleaningUnsubscribeOutcome.Rejected, "rejected")]
    [InlineData(HttpStatusCode.NotFound, CleaningUnsubscribeOutcome.Rejected, "rejected")]
    [InlineData(HttpStatusCode.MethodNotAllowed, CleaningUnsubscribeOutcome.Rejected, "rejected")]
    [InlineData(HttpStatusCode.Gone, CleaningUnsubscribeOutcome.Rejected, "rejected")]
    [InlineData(HttpStatusCode.UnprocessableEntity, CleaningUnsubscribeOutcome.Rejected, "rejected")]
    [InlineData(HttpStatusCode.MovedPermanently, CleaningUnsubscribeOutcome.Uncertain, "did not follow its redirect")]
    [InlineData(HttpStatusCode.Found, CleaningUnsubscribeOutcome.Uncertain, "did not follow its redirect")]
    [InlineData(HttpStatusCode.TemporaryRedirect, CleaningUnsubscribeOutcome.Uncertain, "did not follow its redirect")]
    [InlineData(HttpStatusCode.PermanentRedirect, CleaningUnsubscribeOutcome.Uncertain, "did not follow its redirect")]
    [InlineData(HttpStatusCode.RequestTimeout, CleaningUnsubscribeOutcome.Uncertain, "without a confirmed result")]
    [InlineData(HttpStatusCode.TooManyRequests, CleaningUnsubscribeOutcome.Uncertain, "without a confirmed result")]
    [InlineData(HttpStatusCode.InternalServerError, CleaningUnsubscribeOutcome.Uncertain, "without a confirmed result")]
    [InlineData(HttpStatusCode.BadGateway, CleaningUnsubscribeOutcome.Uncertain, "without a confirmed result")]
    [InlineData(HttpStatusCode.ServiceUnavailable, CleaningUnsubscribeOutcome.Uncertain, "without a confirmed result")]
    public async Task One_click_unsubscribe_classifies_http_outcomes_without_false_success(
        HttpStatusCode statusCode,
        CleaningUnsubscribeOutcome expectedOutcome,
        string expectedDetailFragment)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(statusCode));
        var service = new CleaningUnsubscribeService(new HttpClient(handler));

        var result = await service.ExecuteOneClickAsync("https://unsubscribe.example.com/optout?tok=opaque-token", CancellationToken.None);

        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(expectedOutcome == CleaningUnsubscribeOutcome.Accepted, result.Succeeded);
        Assert.Equal((int)statusCode, result.StatusCode);
        Assert.Contains(expectedDetailFragment, result.Detail, StringComparison.OrdinalIgnoreCase);

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("List-Unsubscribe=One-Click", captured.Body);
        Assert.Contains("text/plain", captured.AcceptHeader, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("opaque-token", result.Detail, StringComparison.Ordinal);
    }

    // CA-FINAL-07 (L1335): destination URI rewrite by an underlying client handler, network fault,
    // timeout/cancellation, and explicit retry after ambiguous POST stay Uncertain and safe.
    [Fact]
    public async Task One_click_unsubscribe_reports_uncertain_on_uri_rewrite_network_fault_timeout_cancel_and_retry()
    {
        var uriChangedHandler = new ScriptedHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Post, "https://other.example.com/redirected")
            };
            return response;
        });
        var uriChangedService = new CleaningUnsubscribeService(new HttpClient(uriChangedHandler));
        var uriChangedResult = await uriChangedService.ExecuteOneClickAsync("https://unsubscribe.example.com/one", CancellationToken.None);
        Assert.Equal(CleaningUnsubscribeOutcome.Uncertain, uriChangedResult.Outcome);
        Assert.False(uriChangedResult.Succeeded);
        Assert.Contains("changed the unsubscribe destination", uriChangedResult.Detail, StringComparison.Ordinal);

        var attempt = 0;
        var retryHandler = new ScriptedHandler(ctx =>
        {
            attempt++;
            return attempt switch
            {
                1 => throw new HttpRequestException("Connection reset"),
                2 => throw new TaskCanceledException("Simulated timeout or caller cancellation", null, ctx.CancellationToken),
                _ => new HttpResponseMessage(HttpStatusCode.NoContent)
            };
        });
        var retryService = new CleaningUnsubscribeService(new HttpClient(retryHandler));

        var networkFailure = await retryService.ExecuteOneClickAsync("https://unsubscribe.example.com/two?secret=abc", CancellationToken.None);
        Assert.Equal(CleaningUnsubscribeOutcome.Uncertain, networkFailure.Outcome);
        Assert.Null(networkFailure.StatusCode);
        Assert.Contains("could not verify", networkFailure.Detail, StringComparison.OrdinalIgnoreCase);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceledResult = await retryService.ExecuteOneClickAsync("https://unsubscribe.example.com/two?secret=abc", cts.Token);
        Assert.Equal(CleaningUnsubscribeOutcome.Uncertain, canceledResult.Outcome);
        Assert.Null(canceledResult.StatusCode);

        // Explicit manual retry makes one new POST without erasing prior uncertain attempts.
        var manualRetry = await retryService.ExecuteOneClickAsync("https://unsubscribe.example.com/two?secret=abc", CancellationToken.None);
        Assert.Equal(CleaningUnsubscribeOutcome.Accepted, manualRetry.Outcome);
        Assert.Equal(204, manualRetry.StatusCode);
        Assert.Equal(3, retryHandler.Requests.Count);
    }

    // CA-CURRENT-06 (L1334) & CA-FINAL-07 (L1335): redacted encrypted unsubscribe receipts,
    // bounded retention, zero plaintext token storage, and CleaningOperationBatchStore + local
    // queue ownership preserving post-ACK Archive / MarkRead gating vs unconfirmed/deferred holds.
    [Fact]
    public async Task Unsubscribe_history_store_redacts_targets_encrypts_receipts_and_guards_batch_queue_ownership()
    {
        var root = CreateCanonicalTempDirectory("tapal-unsub-ca06-");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var historyStore = new CleaningUnsubscribeHistoryStore(platform);
            var batchStore = new CleaningOperationBatchStore(platform);
            var mailStore = new SqliteLocalMailStore(new TapalStoreOptions(
                Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                Path.Combine(platform.Paths.DataDirectory, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true));
            await mailStore.InitializeAsync(CancellationToken.None);

            const string secretUrl = "https://unsubscribe.example.com/confirm?tok=PRIVATE-USER-SECRET-TOKEN";
            const string rawDetailToken = "raw error leaking PRIVATE-USER-SECRET-TOKEN";

            var accepted = await historyStore.AppendAsync(
                "list-id:news.example.com",
                "List: news.example.com",
                "One-click",
                CleaningUnsubscribeState.Requested,
                secretUrl,
                rawDetailToken,
                204,
                CancellationToken.None);
            var uncertain = await historyStore.AppendAsync(
                "list-id:news.example.com",
                "List: news.example.com",
                "One-click",
                CleaningUnsubscribeState.Uncertain,
                secretUrl,
                rawDetailToken,
                503,
                CancellationToken.None);
            var rejected = await historyStore.AppendAsync(
                "list-id:news.example.com",
                "List: news.example.com",
                "One-click",
                CleaningUnsubscribeState.Failed,
                secretUrl,
                rawDetailToken,
                404,
                CancellationToken.None);
            var cancelled = await historyStore.AppendAsync(
                "list-id:news.example.com",
                "List: news.example.com",
                "One-click",
                CleaningUnsubscribeState.UserCancelled,
                secretUrl,
                rawDetailToken,
                null,
                CancellationToken.None);
            var mailtoDeferred = await historyStore.AppendAsync(
                "list-id:manual.example.com",
                "List: manual.example.com",
                "Mailto",
                CleaningUnsubscribeState.Deferred,
                "mailto:leave@example.com?token=secret-mailto",
                "Prepared unsubscribe draft; user must review and send manually.",
                null,
                CancellationToken.None);

            Assert.All(
                new[] { accepted, uncertain, rejected, cancelled, mailtoDeferred },
                item =>
                {
                    Assert.Equal("[redacted unsubscribe target]", item.Target);
                    Assert.DoesNotContain("PRIVATE-USER-SECRET-TOKEN", item.Target, StringComparison.Ordinal);
                });

            Assert.All(
                new[] { accepted, uncertain, rejected, cancelled },
                item => Assert.DoesNotContain("PRIVATE-USER-SECRET-TOKEN", item.Detail, StringComparison.Ordinal));
            Assert.Contains("accepted", accepted.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unknown", uncertain.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("HTTP 404", rejected.Detail, StringComparison.Ordinal);
            Assert.Contains("User cancelled", cancelled.Detail, StringComparison.Ordinal);

            var recent = await historyStore.ListRecentAsync(CancellationToken.None);
            Assert.Equal(5, recent.Count);
            Assert.All(recent, item => Assert.Equal("[redacted unsubscribe target]", item.Target));

            var rawHistoryFile = await File.ReadAllTextAsync(
                Path.Combine(platform.Paths.ConfigDirectory, "cleaning-unsubscribe-history.json"),
                CancellationToken.None);
            Assert.Contains("AES-256-GCM", rawHistoryFile, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE-USER-SECRET-TOKEN", rawHistoryFile, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-mailto", rawHistoryFile, StringComparison.Ordinal);

            // Batch ownership: only confirmed post-ACK follow-up (Archive or MarkRead) records queued work;
            // failed/uncertain/mailto paths record zero follow-up cleanup batches or queued operations.
            var now = DateTimeOffset.UtcNow;
            var batch = new CleaningOperationBatchRecord(
                "batch-post-ack-archive",
                now,
                now,
                "list-id:news.example.com",
                "List: news.example.com",
                "unsubscribe-archive",
                "Unsubscribe + Archive",
                CleaningOperationBatchState.Completed,
                2,
                2,
                0,
                0,
                [
                    new CleaningOperationBatchItem(
                        "msg-1",
                        "acct-1",
                        nameof(MessageOperationKind.Archive),
                        CleaningOperationItemState.QueuedForProviderReplay,
                        "Archived locally; queued for provider replay.",
                        "op-archive-1")
                    {
                        OriginalReplayWitness = new OriginalCleaningReplayWitness(
                            1,
                            "op-archive-1",
                            MessageOperationKind.Archive,
                            "acct-1",
                            "msg-1",
                            now,
                            new string('0', 64),
                            new QueueCreationIdentity("acct-1", "inc-acct-1", MailProviderKind.MicrosoftGraph, "user@example.com"),
                            new MessageMoveExpectedRoute(
                                "acct-1-inbox",
                                WellKnownFolder.Inbox,
                                "INBOX",
                                "prov-msg-1",
                                null,
                                WellKnownFolder.Archive,
                                "Archive"),
                            "acct-1-archive",
                            "inc-1",
                            "gen-1",
                            "place-1")
                    },
                    new CleaningOperationBatchItem(
                        "msg-2",
                        "acct-1",
                        nameof(MessageOperationKind.MarkRead),
                        CleaningOperationItemState.CompletedLocalOnly,
                        "Marked read locally.",
                        null)
                ]);
            await batchStore.SaveAsync(batch, CancellationToken.None);
            var savedBatches = await batchStore.ListRecentAsync(CancellationToken.None);
            var stored = Assert.Single(savedBatches);
            Assert.Equal("batch-post-ack-archive", stored.Id);
            Assert.Equal(2, stored.Items.Count);
            Assert.Empty(await mailStore.ListQueuedOperationsAsync(50, CancellationToken.None));

            var progress = CleaningOperationProgressCalculator.Build(
                stored,
                [
                    new QueuedMailOperation(
                        "op-archive-1",
                        MessageOperationKind.Archive,
                        "acct-1",
                        "msg-1",
                        now,
                        "{}",
                        0)
                ],
                now);
            Assert.Equal(2, progress.TotalItems);
            Assert.Equal(1, progress.LocalOnly);
            Assert.Equal(1, progress.ProviderReady);
            Assert.Equal(0, progress.AttentionCount);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static async Task SeedAccountAndInboxAsync(SqliteLocalMailStore store, string accountId, string address)
    {
        await store.UpsertAccountAsync(
            new MailAccount(accountId, "Account", address, MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = Guid.NewGuid().ToString("N")
            },
            CancellationToken.None);
        await store.UpsertFoldersAsync(
            [
                new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 3),
                new MailFolder($"{accountId}-archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
            ],
            CancellationToken.None);
    }

    private static async Task SeedNewsletterAsync(
        SqliteLocalMailStore store,
        string id,
        string accountId,
        string folderId,
        string from,
        string subject,
        string extraHeaders)
    {
        var body = $"Newsletter body for {subject}";
        await store.UpsertMessageAsync(
            new MailMessage(
                new MailMessageSummary(
                    id,
                    accountId,
                    folderId,
                    from,
                    [$"{accountId}@example.com"],
                    [],
                    subject,
                    body,
                    DateTimeOffset.UtcNow,
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    $"thread-{id}",
                    $"provider-{id}"),
                body,
                $"<p>{body}</p>",
                [new MimePart("text/plain", null, body.Length, $"parts/{id}.txt")],
                [],
                IsBodyTruncated: false),
            $"raw/{id}.eml",
            CancellationToken.None);
        var mime = $"From: {from}\r\nTo: {accountId}@example.com\r\nSubject: {subject}\r\n{extraHeaders}\r\n{body}";
        await store.SaveRawMimeAsync(
            id,
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(mime)),
            CancellationToken.None);
    }

    private static string CreateCanonicalTempDirectory(string prefix)
    {
        var baseDir = Path.GetFullPath(Path.GetTempPath());
        if (OperatingSystem.IsMacOS())
        {
            if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
        }
        var path = Path.Combine(baseDir, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class ScriptedHandler(
        Func<ScriptedRequestContext, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var accept = string.Join(", ", request.Headers.Accept.Select(h => h.ToString()));
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri, body, accept));
            return responder(new ScriptedRequestContext(request, cancellationToken));
        }
    }

    private sealed record ScriptedRequestContext(HttpRequestMessage Request, CancellationToken CancellationToken);

    private sealed record RecordedRequest(HttpMethod Method, Uri? Uri, string Body, string AcceptHeader);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode statusCode;

        public RecordingHandler(HttpStatusCode statusCode)
        {
            this.statusCode = statusCode;
        }

        public int RequestCount { get; private set; }

        public HttpMethod? RequestMethod { get; private set; }

        public Uri? RequestUri { get; private set; }

        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestMethod = request.Method;
            RequestUri = request.RequestUri;
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("ok")
            };
        }
    }
}
