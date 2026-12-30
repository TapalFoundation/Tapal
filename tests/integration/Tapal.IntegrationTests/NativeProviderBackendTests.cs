using System.Net;
using System.Text;
using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.OAuth;

namespace Tapal.IntegrationTests;

[Collection("TapalIntegrationHeavySequential")]
public sealed class NativeProviderBackendTests
{
    [Fact]
    public async Task Gmail_http_send_carries_stable_operation_identity_in_mime_headers()
    {
        var handler = new CapturingMailHttpHandler(HttpStatusCode.OK, "{\"id\":\"sent-1\"}");
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            new Uri("https://gmail.test/"));
        const string identity = "0123456789abcdef0123456789abcdef";

        await client.SendAsync(
            new GmailAccountSettings("acct", "Gmail", "reader@gmail.com", "secret"),
            "token",
            GmailDraft("Header identity") with { ClientOperationId = identity },
            CancellationToken.None);

        using var requestJson = JsonDocument.Parse(handler.Body);
        var raw = DecodeBase64Url(requestJson.RootElement.GetProperty("raw").GetString()!);
        Assert.Contains($"Message-ID: <{identity}@tapal.invalid>", raw, StringComparison.Ordinal);
        Assert.Contains($"{ProviderOperationIdentity.HeaderName}: {identity}", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_http_send_carries_stable_operation_identity_in_internet_headers()
    {
        var handler = new CapturingMailHttpHandler(HttpStatusCode.Accepted, string.Empty);
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.test/"));
        const string identity = "fedcba9876543210fedcba9876543210";

        await client.SendAsync(
            new GraphAccountSettings("acct", "Outlook", "reader@outlook.com", "secret"),
            "token",
            GraphDraft("Header identity") with { ClientOperationId = identity },
            CancellationToken.None);

        using var requestJson = JsonDocument.Parse(handler.Body);
        var header = Assert.Single(
            requestJson.RootElement
                .GetProperty("message")
                .GetProperty("internetMessageHeaders")
                .EnumerateArray());
        Assert.Equal(ProviderOperationIdentity.HeaderName, header.GetProperty("name").GetString());
        Assert.Equal(identity, header.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Gmail_http_reconciliation_queries_the_stable_message_id()
    {
        const string identity = "0123456789abcdef0123456789abcdef";
        var handler = new CapturingMailHttpHandler(
            HttpStatusCode.OK,
            "{\"messages\":[{\"id\":\"sent-1\"}]}");
        var client = new GmailHttpApiClient(
            new HttpClient(handler),
            new Uri("https://gmail.test/"));

        var found = await client.ContainsOperationIdentityAsync(
            new GmailAccountSettings("acct", "Gmail", "reader@gmail.com", "secret"),
            "token",
            identity,
            MessageOperationKind.Send,
            CancellationToken.None);

        Assert.True(found);
        Assert.Contains(
            $"rfc822msgid:<{identity}@tapal.invalid>",
            Uri.UnescapeDataString(handler.RequestUri!.Query),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_http_reconciliation_scans_selected_sent_headers()
    {
        const string identity = "fedcba9876543210fedcba9876543210";
        var handler = new CapturingMailHttpHandler(
            HttpStatusCode.OK,
            JsonSerializer.Serialize(new
            {
                value = new[]
                {
                    new
                    {
                        id = "sent-1",
                        internetMessageHeaders = new[]
                        {
                            new { name = ProviderOperationIdentity.HeaderName, value = identity }
                        }
                    }
                }
            }));
        var client = new GraphHttpMailClient(
            new HttpClient(handler),
            new Uri("https://graph.test/"));

        var found = await client.ContainsOperationIdentityAsync(
            new GraphAccountSettings("acct", "Outlook", "reader@outlook.com", "secret"),
            "token",
            identity,
            MessageOperationKind.Send,
            CancellationToken.None);

        Assert.True(found);
        Assert.Contains("mailFolders/sentitems/messages", handler.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("internetMessageHeaders", handler.RequestUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gmail_http_fallback_refuses_a_paginated_candidate_search()
    {
        var handler = new CapturingMailHttpHandler(
            HttpStatusCode.OK,
            "{\"messages\":[],\"nextPageToken\":\"more\"}");
        var client = new GmailHttpApiClient(new HttpClient(handler), new Uri("https://gmail.test/"));
        var criteria = FallbackCriteria();

        var result = await client.FindFallbackMatchesAsync(
            new GmailAccountSettings("acct", "Gmail", "reader@gmail.com", "secret"),
            "token",
            criteria,
            MessageOperationKind.Send,
            CancellationToken.None);

        Assert.False(result.SearchComplete);
        var query = Uri.UnescapeDataString(handler.RequestUri!.Query);
        Assert.Contains("in:sent", query, StringComparison.Ordinal);
        Assert.Contains($"after:{criteria.WindowStart.ToUnixTimeSeconds()}", query, StringComparison.Ordinal);
        Assert.Contains($"before:{criteria.WindowEnd.ToUnixTimeSeconds()}", query, StringComparison.Ordinal);
        Assert.Contains("maxResults=21", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_http_fallback_refuses_a_paginated_candidate_search()
    {
        var handler = new CapturingMailHttpHandler(
            HttpStatusCode.OK,
            "{\"value\":[],\"@odata.nextLink\":\"https://graph.test/next\"}");
        var client = new GraphHttpMailClient(new HttpClient(handler), new Uri("https://graph.test/"));

        var result = await client.FindFallbackMatchesAsync(
            new GraphAccountSettings("acct", "Outlook", "reader@outlook.com", "secret"),
            "token",
            FallbackCriteria(),
            MessageOperationKind.SaveDraft,
            CancellationToken.None);

        Assert.False(result.SearchComplete);
        var query = Uri.UnescapeDataString(handler.RequestUri!.Query);
        Assert.Contains("$top=21", query, StringComparison.Ordinal);
        Assert.Contains("lastModifiedDateTime ge", query, StringComparison.Ordinal);
        Assert.Contains("$orderby=lastModifiedDateTime desc", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gmail_http_fallback_accepts_one_exact_hydrated_candidate()
    {
        var criteria = ExactFallbackCriteria();
        var mime = ExactFallbackMime();
        var internalDate = DateTimeOffset.Parse("2026-07-11T10:10:00Z")
            .ToUnixTimeMilliseconds()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        var handler = new SequencedMailHttpHandler(
            SequencedMailHttpHandler.Json("{\"messages\":[{\"id\":\"sent-1\"}]}"),
            SequencedMailHttpHandler.Json(JsonSerializer.Serialize(new
            {
                id = "sent-1",
                threadId = "thread-1",
                labelIds = new[] { "SENT" },
                snippet = "Body",
                internalDate,
                payload = new
                {
                    partId = "0",
                    mimeType = "text/plain",
                    filename = string.Empty,
                    headers = new[]
                    {
                        new { name = "From", value = "reader@example.com" },
                        new { name = "To", value = "target@example.com" },
                        new { name = "Subject", value = "Fallback fingerprint" }
                    },
                    body = new { data = EncodeBase64Url(Encoding.UTF8.GetBytes("Body")), size = 4 },
                    parts = Array.Empty<object>()
                }
            })),
            SequencedMailHttpHandler.Json(JsonSerializer.Serialize(new
            {
                id = "sent-1",
                raw = EncodeBase64Url(mime)
            })));
        var client = new GmailHttpApiClient(new HttpClient(handler), new Uri("https://gmail.test/"));

        var result = await client.FindFallbackMatchesAsync(
            new GmailAccountSettings("acct", "Gmail", "reader@gmail.com", "secret"),
            "token",
            criteria,
            MessageOperationKind.Send,
            CancellationToken.None);

        Assert.True(result.HasUniqueExactMatch);
        Assert.Equal(3, handler.RequestUris.Count);
        Assert.Contains("users/me/messages", handler.RequestUris[0].AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("format=metadata", handler.RequestUris[1].Query, StringComparison.Ordinal);
        Assert.Contains("format=raw", handler.RequestUris[2].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_http_fallback_accepts_one_exact_hydrated_candidate()
    {
        var criteria = ExactFallbackCriteria();
        var handler = new SequencedMailHttpHandler(
            SequencedMailHttpHandler.Json(
                "{\"value\":[{\"id\":\"sent-1\",\"sentDateTime\":\"2026-07-11T10:10:00Z\"}]}"),
            SequencedMailHttpHandler.Bytes(ExactFallbackMime(), "message/rfc822"));
        var client = new GraphHttpMailClient(new HttpClient(handler), new Uri("https://graph.test/"));

        var result = await client.FindFallbackMatchesAsync(
            new GraphAccountSettings("acct", "Outlook", "reader@outlook.com", "secret"),
            "token",
            criteria,
            MessageOperationKind.Send,
            CancellationToken.None);

        Assert.True(result.HasUniqueExactMatch);
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Contains("mailFolders/sentitems/messages", handler.RequestUris[0].AbsolutePath, StringComparison.Ordinal);
        Assert.EndsWith("/me/messages/sent-1/$value", handler.RequestUris[1].AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gmail_http_operation_state_reads_labels_without_downloading_message_content()
    {
        var handler = new CapturingMailHttpHandler(
            HttpStatusCode.OK,
            "{\"id\":\"message-1\",\"labelIds\":[\"INBOX\",\"STARRED\"]}");
        var client = new GmailHttpApiClient(new HttpClient(handler), new Uri("https://gmail.test/"));

        var state = await client.GetMessageStateAsync(
            new GmailAccountSettings("acct", "Gmail", "reader@gmail.com", "secret"),
            "token",
            "message-1",
            CancellationToken.None);

        Assert.True(state.Exists);
        Assert.Equal(["INBOX", "STARRED"], state.LabelIds);
        Assert.Contains("format=metadata", handler.RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("fields=id,labelIds", handler.RequestUri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Graph_http_operation_state_treats_not_found_as_missing_without_body_download()
    {
        var handler = new CapturingMailHttpHandler(HttpStatusCode.NotFound, "{}");
        var client = new GraphHttpMailClient(new HttpClient(handler), new Uri("https://graph.test/"));

        var state = await client.GetMessageStateAsync(
            new GraphAccountSettings("acct", "Outlook", "reader@outlook.com", "secret"),
            "token",
            "message-1",
            CancellationToken.None);

        Assert.False(state.Exists);
        Assert.Contains("$select=id", Uri.UnescapeDataString(handler.RequestUri!.Query), StringComparison.Ordinal);
        Assert.DoesNotContain("attachments", handler.RequestUri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gmail_http_unauthorized_response_uses_redacted_typed_authentication_failure()
    {
        var handler = new CapturingMailHttpHandler(
            HttpStatusCode.Unauthorized,
            "{\"error\":\"invalid_token\",\"private\":\"ceo@example.com bearer-secret\"}");
        var client = new GmailHttpApiClient(new HttpClient(handler), new Uri("https://gmail.test/"));

        var exception = await Assert.ThrowsAsync<ProviderAuthenticationRejectedException>(() =>
            client.ModifyLabelsAsync(
                new GmailAccountSettings("acct", "Gmail", "reader@gmail.com", "secret"),
                "rejected-access-token",
                new GmailLabelMutation("message-1", ["STARRED"], []),
                CancellationToken.None));

        Assert.Equal("gmail", exception.ProviderId);
        Assert.DoesNotContain("ceo@example.com", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bearer-secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_http_unauthorized_response_uses_redacted_typed_authentication_failure()
    {
        var handler = new CapturingMailHttpHandler(
            HttpStatusCode.Unauthorized,
            "{\"error\":{\"code\":\"InvalidAuthenticationToken\",\"message\":\"private tenant transcript\"}}");
        var client = new GraphHttpMailClient(new HttpClient(handler), new Uri("https://graph.test/"));

        var exception = await Assert.ThrowsAsync<ProviderAuthenticationRejectedException>(() =>
            client.SetReadAsync(
                new GraphAccountSettings("acct", "Outlook", "reader@outlook.com", "secret"),
                "rejected-access-token",
                new GraphReadOperation("message-1", true),
                CancellationToken.None));

        Assert.Equal("microsoft-graph", exception.ProviderId);
        Assert.DoesNotContain("private tenant transcript", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gmail_http_missing_message_response_is_typed_only_for_message_mutations()
    {
        var handler = new CapturingMailHttpHandler(HttpStatusCode.NotFound, "{\"private\":\"message transcript\"}");
        var client = new GmailHttpApiClient(new HttpClient(handler), new Uri("https://gmail.test/"));

        var exception = await Assert.ThrowsAsync<ProviderMessageNotFoundException>(() =>
            client.ModifyLabelsAsync(
                new GmailAccountSettings("acct", "Gmail", "reader@gmail.com", "secret"),
                "access-token",
                new GmailLabelMutation("missing-message", ["STARRED"], []),
                CancellationToken.None));

        Assert.Equal("gmail", exception.ProviderId);
        Assert.DoesNotContain("message transcript", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Graph_http_missing_message_response_is_typed_only_for_message_mutations()
    {
        var handler = new CapturingMailHttpHandler(HttpStatusCode.NotFound, "{\"private\":\"tenant transcript\"}");
        var client = new GraphHttpMailClient(new HttpClient(handler), new Uri("https://graph.test/"));

        var exception = await Assert.ThrowsAsync<ProviderMessageNotFoundException>(() =>
            client.SetReadAsync(
                new GraphAccountSettings("acct", "Outlook", "reader@outlook.com", "secret"),
                "access-token",
                new GraphReadOperation("missing-message", true),
                CancellationToken.None));

        Assert.Equal("microsoft-graph", exception.ProviderId);
        Assert.DoesNotContain("tenant transcript", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gmail_sync_imports_labels_threads_attachments_and_replays_operations()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                AccountId: "acct-gmail",
                DisplayName: "Gmail",
                EmailAddress: "reader@gmail.com",
                CredentialSecretName: "tapal.gmail.token",
                MaxMessagesPerLabel: 25));
        var client = new FakeGmailClient
        {
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject,
            Labels =
            [
                new GmailLabel("INBOX", "INBOX", "system", null),
                new GmailLabel("STARRED", "STARRED", "system", null),
                new GmailLabel("Label_Project", "Project", "user", "#22c55e")
            ]
        };
        var summary = new GmailMessageSummary(
            Id: "gmail-1",
            ThreadId: "thread-1",
            LabelIds: ["INBOX", "STARRED", "Label_Project"],
            From: "pm@example.com",
            To: ["reader@gmail.com"],
            Cc: [],
            Subject: "Roadmap",
            Snippet: "Phase 7 roadmap",
            Date: DateTimeOffset.Parse("2026-05-22T12:00:00Z"),
            IsUnread: true,
            IsStarred: true,
            HasAttachments: true);
        client.SummariesByLabel["INBOX"] = [summary];
        client.Messages[summary.Id] = new GmailMessage(
            Summary: summary,
            PlainTextBody: "Full Gmail body",
            HtmlBody: "<p>Full Gmail body</p>",
            RawMime: Encoding.UTF8.GetBytes("Subject: Roadmap\r\n\r\nFull Gmail body"),
            Parts: [],
            Attachments: [new GmailAttachment("att-1", "roadmap.txt", "text/plain", Encoding.UTF8.GetBytes("plan"))]);
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);

        var result = await service.SyncAsync(
            settings,
            new GmailSyncOptions(DownloadBodies: true, BodyDownloadLimitPerLabel: 10),
            CancellationToken.None);
        var gmailFolders = await fixture.Store.ListFoldersAsync(settings.AccountId, CancellationToken.None);
        var gmailInboxFolder = gmailFolders.First(folder => folder.Kind == WellKnownFolder.Inbox);
        var syncedGmailMessageId = Assert.Single(
            (await fixture.Store.ListMessagesAsync(settings.AccountId, gmailInboxFolder.Id, new PageRequest(0, 10), CancellationToken.None)).Items).Id;
        await service.QueueSendAsync(settings, GmailDraft("Send through Gmail"), CancellationToken.None);
        await service.QueueDraftAsync(settings, GmailDraft("Draft through Gmail"), CancellationToken.None);
        await service.QueueMarkReadAsync(settings, summary.Id, isRead: true, localMessageId: syncedGmailMessageId, CancellationToken.None);
        await service.QueueFlagAsync(settings, summary.Id, isFlagged: false, localMessageId: syncedGmailMessageId, CancellationToken.None);
        await service.QueueArchiveAsync(settings, summary.Id, localMessageId: syncedGmailMessageId, CancellationToken.None);
        await service.QueueDeleteAsync(settings, summary.Id, permanent: false, localMessageId: syncedGmailMessageId, CancellationToken.None);
        var replay = await service.ReplayQueuedOperationsAsync(settings, 20, CancellationToken.None);
        var search = await fixture.Store.SearchAsync(
            new MailSearchQuery(
                Query: "roadmap",
                AccountIds: [settings.AccountId],
                FolderId: null,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false),
            new PageRequest(0, 10),
            CancellationToken.None);
        var read = await fixture.Store.ReadMessageAsync(search.Items.Single().Id, CancellationToken.None);

        Assert.Equal(3, result.FoldersDiscovered);
        Assert.Equal(1, result.BodiesDownloaded);
        Assert.Equal(6, replay.Succeeded);
        Assert.Single(client.Sent);
        Assert.Single(client.Drafts);
        Assert.Equal(3, client.LabelMutations.Count);
        Assert.Single(client.Trashed);
        Assert.Single(search.Items);
        Assert.NotNull(read);
        Assert.Single(read.Attachments);

        client.FailNextSendWithRateLimit = true;
        await service.QueueSendAsync(settings, GmailDraft("Rate limited"), CancellationToken.None);
        var failedReplay = await service.ReplayQueuedOperationsAsync(settings, 20, CancellationToken.None);
        var replayable = await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None);
        var queued = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);

        Assert.Equal(1, failedReplay.Failed);
        Assert.Empty(replayable);
        var scheduled = Assert.Single(queued);
        Assert.Equal(1, scheduled.AttemptCount);
        Assert.NotNull(scheduled.AvailableAt);
        Assert.True(scheduled.AvailableAt > DateTimeOffset.UtcNow);
        Assert.Contains("rate limiting", scheduled.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gmail_rejected_token_during_send_refreshes_once_and_completes_under_same_claim()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                "acct-gmail-token-refresh",
                "Gmail",
                "reader@gmail.com",
                "tapal.gmail.token"));
        var client = new FakeGmailClient
        {
            RejectedAccessToken = "stale-access",
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        var accessTokens = new RotatingAccessTokenProvider("stale-access", "renewed-access");
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            accessTokens,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await service.QueueSendAsync(settings, GmailDraft("Refresh during send"), CancellationToken.None);

        var replay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);

        Assert.Equal(1, replay.Succeeded);
        Assert.Equal(0, replay.Failed);
        Assert.Equal(1, accessTokens.RefreshCalls);
        Assert.Equal(["stale-access", "renewed-access"], client.SendAccessTokens);
        Assert.Single(client.Sent);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Gmail_repeated_authentication_rejection_requires_reconnect_without_uncertain_send_review()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                "acct-gmail-token-rejected",
                "Gmail",
                "reader@gmail.com",
                "tapal.gmail.token"));
        var client = new FakeGmailClient
        {
            RejectAllAccessTokens = true,
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        var accessTokens = new RotatingAccessTokenProvider("stale-access", "renewed-access");
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            accessTokens,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await service.QueueSendAsync(settings, GmailDraft("Reconnect before send"), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<OAuthReconnectRequiredException>(() =>
            service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None));
        var queued = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        Assert.Contains("Sign in again", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, accessTokens.RefreshCalls);
        Assert.Equal(["stale-access", "renewed-access"], client.SendAccessTokens);
        Assert.Empty(client.Sent);
        Assert.False(queued.RequiresReview);
        Assert.Equal(1, queued.AttemptCount);
        Assert.Contains("sign-in", queued.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stale-access", queued.LastError, StringComparison.Ordinal);
        Assert.DoesNotContain("renewed-access", queued.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gmail_remote_deletion_conflicts_fresh_action_but_satisfies_idempotent_delete()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                "acct-gmail-offline-conflict",
                "Gmail",
                "reader@gmail.com",
                "tapal.gmail.token"));
        var client = new FakeGmailClient
        {
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        client.MissingMessageIds.Add("removed-message");
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-removed", "removed-message", "INBOX");
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await service.QueueMarkReadAsync(
            settings,
            "removed-message",
            isRead: true,
            localMessageId: "local-removed",
            CancellationToken.None);
        await service.QueueDeleteAsync(
            settings,
            "removed-message",
            permanent: false,
            localMessageId: "local-removed",
            CancellationToken.None);

        var replay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        var conflict = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var secondReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);

        Assert.Equal(2, replay.Processed);
        Assert.Equal(1, replay.Succeeded);
        Assert.Equal(1, replay.Conflicted);
        Assert.Equal(0, replay.Failed);
        Assert.Equal(MessageOperationKind.MarkRead, conflict.Kind);
        Assert.True(conflict.HasConflict);
        Assert.False(conflict.RequiresReview);
        Assert.Contains("will not retry", conflict.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, secondReplay.Processed);
        Assert.Empty(client.LabelMutations);
        Assert.Empty(client.Trashed);
    }

    [Fact]
    public async Task Gmail_overlapping_replay_claims_send_once()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                AccountId: "acct-gmail-overlap",
                DisplayName: "Gmail",
                EmailAddress: "reader@gmail.com",
                CredentialSecretName: "tapal.gmail.token",
                MaxMessagesPerLabel: 25));
        var client = new FakeGmailClient
        {
            BlockSend = true,
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        var firstService = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var secondService = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await firstService.QueueSendAsync(settings, GmailDraft("Send once"), CancellationToken.None);

        var firstReplay = firstService.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        await client.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondReplayTask = secondService.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        await Task.Delay(100);
        client.AllowSend.TrySetResult();
        var secondReplay = await secondReplayTask;
        var firstResult = await firstReplay;

        Assert.Equal(1, firstResult.Processed);
        Assert.Equal(1, firstResult.Succeeded);
        Assert.Equal(0, secondReplay.Processed);
        Assert.Single(client.Sent);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Gmail_long_provider_call_renews_its_replay_lease()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                AccountId: "acct-gmail-renewal",
                DisplayName: "Gmail",
                EmailAddress: "reader@gmail.com",
                CredentialSecretName: "tapal.gmail.token",
                MaxMessagesPerLabel: 25));
        var client = new FakeGmailClient
        {
            BlockSend = true,
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        var leaseOptions = new OperationReplayLeaseOptions(
            Duration: TimeSpan.FromSeconds(2),
            RenewalInterval: TimeSpan.FromMilliseconds(100));
        var firstService = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            replayLeaseOptions: leaseOptions,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var secondService = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            replayLeaseOptions: leaseOptions,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await firstService.QueueSendAsync(settings, GmailDraft("Long send"), CancellationToken.None);

        var firstReplay = firstService.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        await client.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var initialLease = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None))
            .ReplayLeaseExpiresAt;
        Assert.NotNull(initialLease);

        DateTimeOffset? renewedLease = initialLease;
        for (var attempt = 0; attempt < 40 && renewedLease <= initialLease; attempt++)
        {
            await Task.Delay(50);
            renewedLease = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None))
                .ReplayLeaseExpiresAt;
        }

        Assert.True(renewedLease > initialLease);
        var waitPastInitialLease = initialLease.Value + TimeSpan.FromMilliseconds(250) - DateTimeOffset.UtcNow;
        if (waitPastInitialLease > TimeSpan.Zero)
        {
            await Task.Delay(waitPastInitialLease);
        }

        var activeRenewedLease = Assert.Single(
            await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).ReplayLeaseExpiresAt;
        Assert.True(activeRenewedLease > DateTimeOffset.UtcNow);
        var competingReplayTask = secondService.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        Assert.Empty(await fixture.Store.ClaimPendingOperationsAsync(
            settings.AccountId,
            1,
            "competing-gmail-worker",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddSeconds(10),
            CancellationToken.None));
        client.AllowSend.TrySetResult();
        var competingReplay = await competingReplayTask;
        var completedReplay = await firstReplay;

        Assert.Equal(0, competingReplay.Processed);
        Assert.Equal(1, completedReplay.Succeeded);
        Assert.Single(client.Sent);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Gmail_ambiguous_send_failure_requires_review_and_does_not_auto_replay()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                AccountId: "acct-gmail-ambiguous",
                DisplayName: "Gmail",
                EmailAddress: "reader@gmail.com",
                CredentialSecretName: "tapal.gmail.token",
                MaxMessagesPerLabel: 25));
        var client = new FakeGmailClient
        {
            LoseNextSendResponse = true,
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var queued = await service.QueueSendAsync(
            settings,
            GmailDraft("Check Sent first"),
            CancellationToken.None);

        var firstReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        var secondReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        var review = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        Assert.Equal(1, firstReplay.Processed);
        Assert.Equal(1, firstReplay.Failed);
        Assert.Equal(0, secondReplay.Processed);
        Assert.True(review.RequiresReview);
        Assert.Null(review.AvailableAt);
        Assert.Contains("Check Sent", review.LastError, StringComparison.Ordinal);
        Assert.Equal(
            ProviderOperationIdentity.FromQueueOperation(queued.Id),
            Assert.Single(client.Sent).ClientOperationId);

        client.ReportOperationIdentityPresent = true;
        var reconciliationReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        Assert.Equal(0, reconciliationReplay.Processed);
        Assert.True(reconciliationReplay.HasHeldReview);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).RequiresReview);
    }

    [Fact]
    public async Task Gmail_stripped_marker_fallback_requires_one_complete_exact_match()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                "acct-gmail-fallback",
                "Gmail",
                "reader@gmail.com",
                "tapal.gmail.token"));
        var client = new FakeGmailClient
        {
            LoseNextSendResponse = true,
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await service.QueueSendAsync(settings, GmailDraft("Fallback fingerprint"), CancellationToken.None);

        Assert.Equal(1, (await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None)).Failed);
        var held = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.True(held.RequiresReview);
        Assert.True(ProviderOperationFallbackFingerprint.TryCreate(held, out _));

        var secondReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        Assert.Equal(0, secondReplay.Processed);
        Assert.True(secondReplay.HasHeldReview);
        Assert.Single(client.Sent);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).RequiresReview);
    }

    [Fact]
    public async Task Gmail_recovered_read_and_label_actions_complete_from_provider_state_without_repeating_mutation()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                "acct-gmail-recovered-read",
                "Gmail",
                "reader@gmail.com",
                "tapal.gmail.token"));
        var summary = new GmailMessageSummary(
            "gmail-state-1",
            "thread-1",
            ["INBOX", "Label_Project"],
            "sender@example.com",
            ["reader@gmail.com"],
            [],
            "Already read",
            string.Empty,
            DateTimeOffset.UtcNow,
            IsUnread: false,
            IsStarred: false,
            HasAttachments: false);
        var client = new FakeGmailClient
        {
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        client.Messages[summary.Id] = new GmailMessage(summary, string.Empty, null, [], [], []);
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-gmail-state-1", summary.Id, "INBOX");
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "markread-recovered-gmail",
                MessageOperationKind.MarkRead,
                settings.AccountId,
                "local-gmail-state-1",
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.MarkRead,
                    new MarkReadMailOperation(new RemoteMessageLocation("INBOX", summary.Id), IsRead: true)),
                AttemptCount: 0),
            CancellationToken.None);
        var interruptedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        Assert.Single(await fixture.Store.ClaimPendingOperationsAsync(
            settings.AccountId,
            1,
            OperationReplayLease.CreateOwner("gmail", settings.AccountId),
            interruptedAt,
            interruptedAt.AddMinutes(1),
            CancellationToken.None));
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "applylabel-recovered-gmail",
                MessageOperationKind.ApplyLabel,
                settings.AccountId,
                "local-gmail-state-1",
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.ApplyLabel,
                    new LabelMailOperation(
                        new RemoteMessageLocation("INBOX", summary.Id),
                        "Label_Project",
                        "Project")),
                AttemptCount: 1),
            CancellationToken.None);

        var replay = await new GmailSyncService(
                client,
                fixture.Store,
                fixture.SecretStore,
                queueCreationIdentityIssuer: fixture.ConfigStore)
            .ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);

        Assert.Equal(2, replay.Succeeded);
        Assert.Empty(client.LabelMutations);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Gmail_recovered_action_stays_pending_when_provider_state_cannot_be_verified()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                "acct-gmail-state-unavailable",
                "Gmail",
                "reader@gmail.com",
                "tapal.gmail.token"));
        var client = new FakeGmailClient
        {
            FailStateReads = true,
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-gmail-unavailable-1", "message-1", "INBOX");
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "markread-state-unavailable-gmail",
                MessageOperationKind.MarkRead,
                settings.AccountId,
                "local-gmail-unavailable-1",
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.MarkRead,
                    new MarkReadMailOperation(new RemoteMessageLocation("INBOX", "message-1"), IsRead: true)),
                AttemptCount: 1),
            CancellationToken.None);

        var replay = await new GmailSyncService(
                client,
                fixture.Store,
                fixture.SecretStore,
                queueCreationIdentityIssuer: fixture.ConfigStore)
            .ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        var pending = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        Assert.Equal(1, replay.Failed);
        Assert.Equal(2, pending.AttemptCount);
        Assert.NotNull(pending.AvailableAt);
        Assert.Empty(client.LabelMutations);
    }

    [Fact]
    public async Task Gmail_search_sync_translates_advanced_filters_to_provider_query()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                AccountId: "acct-gmail",
                DisplayName: "Gmail",
                EmailAddress: "reader@gmail.com",
                CredentialSecretName: "tapal.gmail.token",
                MaxMessagesPerLabel: 25,
                SearchQuery: "category:primary"));
        var client = new FakeGmailClient
        {
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject,
            Labels =
            [
                new GmailLabel("INBOX", "INBOX", "system", null),
                new GmailLabel("Label_Project", "Project", "user", "#22c55e")
            ]
        };
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var query = new MailSearchQuery(
            Query: "quarterly planning",
            AccountIds: [settings.AccountId],
            FolderId: null,
            LabelId: null,
            After: new DateOnly(2026, 6, 1),
            Before: new DateOnly(2026, 6, 30),
            UnreadOnly: true,
            FlaggedOnly: true)
        {
            From = "ceo@example.com",
            To = "board@example.com",
            HasAttachments = true
        };

        var translated = GmailSearchQueryBuilder.FromMailSearchQuery(query);
        await service.SyncSearchAsync(
            settings,
            new GmailSyncOptions(DownloadBodies: false, BodyDownloadLimitPerLabel: 0),
            query,
            CancellationToken.None);

        const string expected = "quarterly planning from:ceo@example.com to:board@example.com after:2026/06/01 before:2026/07/01 is:unread is:starred has:attachment";
        Assert.Equal(expected, translated);
        Assert.Equal(2, client.SearchRequests.Count);
        Assert.All(
            client.SearchRequests,
            request => Assert.Equal($"category:primary {expected}", request.SearchQuery));
        Assert.Contains(client.SearchRequests, request => request.LabelId == "INBOX");
        Assert.Contains(client.SearchRequests, request => request.LabelId == "Label_Project");
    }

    [Fact]
    public async Task Graph_sync_imports_categories_folders_and_replays_operations()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                AccountId: "acct-graph",
                DisplayName: "Outlook",
                EmailAddress: "reader@outlook.com",
                CredentialSecretName: "tapal.graph.token",
                MaxMessagesPerFolder: 25));
        var inbox = new GraphMailFolder("inbox", "Inbox", WellKnownFolder.Inbox, 1, 1, null);
        var summary = new GraphMessageSummary(
            Id: "graph-1",
            FolderId: inbox.Id,
            ConversationId: "conversation-1",
            From: "lead@example.com",
            To: ["reader@outlook.com"],
            Cc: [],
            Subject: "Graph native sync",
            BodyPreview: "Category-backed message",
            Date: DateTimeOffset.Parse("2026-05-22T13:00:00Z"),
            IsRead: false,
            IsFlagged: true,
            HasAttachments: true,
            CategoryIds: ["cat-work"]);
        var client = new FakeGraphClient
        {
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId,
            Folders = [inbox],
            Categories = [new GraphCategory("cat-work", "Work", "#0ea5e9")]
        };
        client.SummariesByFolder[inbox.Id] = [summary];
        client.Messages[summary.Id] = new GraphMessage(
            Summary: summary,
            PlainTextBody: "Full Graph body",
            HtmlBody: "<p>Full Graph body</p>",
            RawMime: Encoding.UTF8.GetBytes("Subject: Graph native sync\r\n\r\nFull Graph body"),
            Parts: [],
            Attachments: [new GraphAttachment("att-1", "brief.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", [1, 2, 3])]);
        var service = new GraphMailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);

        var result = await service.SyncAsync(
            settings,
            new GraphSyncOptions(DownloadBodies: true, BodyDownloadLimitPerFolder: 10),
            CancellationToken.None);
        var graphFolders = await fixture.Store.ListFoldersAsync(settings.AccountId, CancellationToken.None);
        var graphInboxFolder = graphFolders.First(folder => folder.Kind == WellKnownFolder.Inbox);
        var syncedGraphMessageId = Assert.Single(
            (await fixture.Store.ListMessagesAsync(settings.AccountId, graphInboxFolder.Id, new PageRequest(0, 10), CancellationToken.None)).Items).Id;
        await service.QueueSendAsync(settings, GraphDraft("Send through Graph"), CancellationToken.None);
        await service.QueueDraftAsync(settings, GraphDraft("Draft through Graph"), CancellationToken.None);
        await service.QueueMoveAsync(settings, summary.Id, "archive", localMessageId: syncedGraphMessageId, CancellationToken.None);
        await service.QueueMarkReadAsync(settings, summary.Id, isRead: true, localMessageId: syncedGraphMessageId, CancellationToken.None);
        await service.QueueFlagAsync(settings, summary.Id, isFlagged: false, localMessageId: syncedGraphMessageId, CancellationToken.None);
        await service.QueueDeleteAsync(settings, summary.Id, permanent: true, localMessageId: syncedGraphMessageId, CancellationToken.None);
        var replay = await service.ReplayQueuedOperationsAsync(settings, 20, CancellationToken.None);
        var search = await fixture.Store.SearchAsync(
            new MailSearchQuery(
                Query: "Graph",
                AccountIds: [settings.AccountId],
                FolderId: null,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false),
            new PageRequest(0, 10),
            CancellationToken.None);

        Assert.Equal(1, result.FoldersDiscovered);
        Assert.Equal(1, result.BodiesDownloaded);
        Assert.Equal(6, replay.Succeeded);
        Assert.Single(client.Sent);
        Assert.Single(client.Drafts);
        Assert.Single(client.Moves);
        Assert.Single(client.ReadSets);
        Assert.Single(client.FlagSets);
        Assert.Single(client.Deletes);
        Assert.Single(search.Items);
    }

    [Fact]
    public async Task Graph_rejected_token_during_send_refreshes_once_and_completes_under_same_claim()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                "acct-graph-token-refresh",
                "Outlook",
                "reader@outlook.com",
                "tapal.graph.token"));
        var client = new FakeGraphClient
        {
            RejectedAccessToken = "stale-access",
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId
        };
        var accessTokens = new RotatingAccessTokenProvider("stale-access", "renewed-access");
        var service = new GraphMailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            accessTokens,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await service.QueueSendAsync(settings, GraphDraft("Refresh during send"), CancellationToken.None);

        var replay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);

        Assert.Equal(1, replay.Succeeded);
        Assert.Equal(0, replay.Failed);
        Assert.Equal(1, accessTokens.RefreshCalls);
        Assert.Equal(["stale-access", "renewed-access"], client.SendAccessTokens);
        Assert.Single(client.Sent);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Graph_remote_deletion_conflicts_fresh_action_but_satisfies_idempotent_delete()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                "acct-graph-offline-conflict",
                "Outlook",
                "reader@outlook.com",
                "tapal.graph.token"));
        var client = new FakeGraphClient
        {
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId
        };
        client.MissingMessageIds.Add("removed-message");
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-removed", "removed-message", "inbox");
        var service = new GraphMailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await service.QueueMoveAsync(
            settings,
            "removed-message",
            "archive",
            localMessageId: "local-removed",
            CancellationToken.None);
        await service.QueueDeleteAsync(
            settings,
            "removed-message",
            permanent: true,
            localMessageId: "local-removed",
            CancellationToken.None);

        var replay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        var held = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        var secondReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);

        Assert.Equal(2, replay.Processed);
        Assert.Equal(0, replay.Succeeded);
        Assert.Equal(0, replay.Conflicted);
        Assert.Equal(2, replay.Failed);
        Assert.True(replay.HasHeldReview);
        Assert.Equal(2, held.Count);
        Assert.All(held, item =>
        {
            Assert.True(item.RequiresReview);
            Assert.False(item.HasConflict);
            Assert.Contains("saved message ID", item.LastError, StringComparison.Ordinal);
        });
        Assert.Equal(0, secondReplay.Processed);
        Assert.Empty(client.Moves);
        Assert.Empty(client.Deletes);
    }

    [Fact]
    public async Task Graph_ambiguous_send_failure_requires_review_and_does_not_auto_replay()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                AccountId: "acct-graph-ambiguous",
                DisplayName: "Outlook",
                EmailAddress: "reader@outlook.com",
                CredentialSecretName: "tapal.graph.token",
                MaxMessagesPerFolder: 25));
        var client = new FakeGraphClient
        {
            LoseNextSendResponse = true,
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId
        };
        var service = new GraphMailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var queued = await service.QueueSendAsync(
            settings,
            GraphDraft("Check Sent first"),
            CancellationToken.None);

        var firstReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        var secondReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        var review = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        Assert.Equal(1, firstReplay.Failed);
        Assert.Equal(0, secondReplay.Processed);
        Assert.True(review.RequiresReview);
        Assert.Contains("Check Sent", review.LastError, StringComparison.Ordinal);
        Assert.Equal(
            ProviderOperationIdentity.FromQueueOperation(queued.Id),
            Assert.Single(client.Sent).ClientOperationId);

        client.ReportOperationIdentityPresent = true;
        var reconciliationReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        Assert.Equal(0, reconciliationReplay.Processed);
        Assert.True(reconciliationReplay.HasHeldReview);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).RequiresReview);
    }

    [Fact]
    public async Task Graph_stripped_marker_fallback_rejects_truncated_search_then_accepts_unique_match()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                "acct-graph-fallback",
                "Outlook",
                "reader@outlook.com",
                "tapal.graph.token"));
        var client = new FakeGraphClient
        {
            LoseNextSendResponse = true,
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId
        };
        var service = new GraphMailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        await service.QueueSendAsync(settings, GraphDraft("Fallback fingerprint"), CancellationToken.None);

        Assert.Equal(1, (await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None)).Failed);
        var held = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.True(held.RequiresReview);
        Assert.True(ProviderOperationFallbackFingerprint.TryCreate(held, out _));

        var secondReplay = await service.ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);
        Assert.Equal(0, secondReplay.Processed);
        Assert.True(secondReplay.HasHeldReview);
        Assert.Single(client.Sent);
        Assert.True(Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).RequiresReview);
    }

    [Fact]
    public async Task Graph_recovered_flag_and_move_actions_complete_from_provider_state_without_repeating_mutation()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                "acct-graph-recovered-flag",
                "Outlook",
                "reader@outlook.com",
                "tapal.graph.token"));
        var summary = new GraphMessageSummary(
            "graph-state-1",
            "inbox",
            "conversation-1",
            "sender@example.com",
            ["reader@outlook.com"],
            [],
            "Already flagged",
            string.Empty,
            DateTimeOffset.UtcNow,
            IsRead: false,
            IsFlagged: true,
            HasAttachments: false,
            CategoryIds: []);
        var client = new FakeGraphClient
        {
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId
        };
        client.Messages[summary.Id] = new GraphMessage(summary, string.Empty, null, [], [], []);
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-graph-state-1", summary.Id, "inbox");
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-graph-missing-1", "graph-moved-and-missing", "inbox");
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "flag-recovered-graph",
                MessageOperationKind.Flag,
                settings.AccountId,
                "local-graph-state-1",
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Flag,
                    new FlagMailOperation(new RemoteMessageLocation("inbox", summary.Id), IsFlagged: true)),
                AttemptCount: 1),
            CancellationToken.None);
        await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            fixture.ConfigStore,
            fixture.Store,
            new QueuedMailOperation(
                "move-recovered-graph",
                MessageOperationKind.Move,
                settings.AccountId,
                "local-graph-missing-1",
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(
                    MessageOperationKind.Move,
                    new MoveMailOperation(
                        new RemoteMessageLocation("inbox", "graph-moved-and-missing"),
                        "archive")),
                AttemptCount: 1),
            CancellationToken.None);

        var replay = await new GraphMailSyncService(
                client,
                fixture.Store,
                fixture.SecretStore,
                queueCreationIdentityIssuer: fixture.ConfigStore)
            .ReplayQueuedOperationsAsync(settings, 10, CancellationToken.None);

        Assert.Equal(1, replay.Succeeded);
        Assert.Equal(1, replay.Failed);
        Assert.True(replay.HasHeldReview);
        Assert.Empty(client.FlagSets);
        Assert.Empty(client.Moves);
        var held = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.Equal(MessageOperationKind.Move, held.Kind);
        Assert.True(held.RequiresReview);
    }

    [Fact]
    public async Task Graph_search_sync_translates_supported_advanced_filters_to_provider_filter()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                AccountId: "acct-graph",
                DisplayName: "Outlook",
                EmailAddress: "reader@outlook.com",
                CredentialSecretName: "tapal.graph.token",
                MaxMessagesPerFolder: 25));
        var inbox = new GraphMailFolder("inbox", "Inbox", WellKnownFolder.Inbox, 0, 0, null);
        var client = new FakeGraphClient
        {
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId,
            Folders = [inbox],
            Categories = []
        };
        var service = new GraphMailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var query = new MailSearchQuery(
            Query: string.Empty,
            AccountIds: [settings.AccountId],
            FolderId: null,
            LabelId: null,
            After: new DateOnly(2026, 6, 1),
            Before: new DateOnly(2026, 6, 30),
            UnreadOnly: true,
            FlaggedOnly: true)
        {
            HasAttachments = true
        };

        var translated = GraphSearchQueryBuilder.FromMailSearchQuery(query, settings.AccountId);
        await service.SyncSearchAsync(
            settings,
            new GraphSyncOptions(DownloadBodies: false, BodyDownloadLimitPerFolder: 0),
            query,
            CancellationToken.None);

        const string expectedFilter = "receivedDateTime ge 2026-06-01T00:00:00Z and receivedDateTime lt 2026-07-01T00:00:00Z and isRead eq false and flag/flagStatus eq 'flagged' and hasAttachments eq true";
        Assert.NotNull(translated);
        Assert.Equal(expectedFilter, translated.Filter);
        Assert.Null(translated.Search);
        var request = Assert.Single(client.MessageQueries);
        Assert.Equal(inbox.Id, request.FolderId);
        Assert.Equal(expectedFilter, request.Query?.Filter);
        Assert.Null(request.Query?.Search);
        Assert.Throws<NotSupportedException>(() => GraphSearchQueryBuilder.FromMailSearchQuery(query));
        Assert.Throws<NotSupportedException>(() => GraphSearchQueryBuilder.FromMailSearchQuery(query with { Query = "quarterly planning" }, settings.AccountId));
        Assert.Throws<NotSupportedException>(() => GraphSearchQueryBuilder.FromMailSearchQuery(query with { From = "ceo@example.com" }, settings.AccountId));
    }

    [Fact]
    public async Task Gmail_replays_provider_neutral_queue_payloads()
    {
        using var fixture = ProviderFixture.Create("tapal.gmail.token");
        var settings = await fixture.ProvisionGmailAsync(
            new GmailAccountSettings(
                AccountId: "acct-gmail-neutral",
                DisplayName: "Gmail",
                EmailAddress: "reader@gmail.com",
                CredentialSecretName: "tapal.gmail.token",
                MaxMessagesPerLabel: 25));
        var client = new FakeGmailClient
        {
            EmailAddress = settings.EmailAddress,
            GoogleSubject = settings.GooglePrincipal!.Subject
        };
        var service = new GmailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var location = new RemoteMessageLocation("INBOX", "gmail-provider-1");
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-1", "gmail-provider-1", "INBOX");

        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Send,
            MailRequest(settings.EmailAddress, "Neutral Gmail send"));
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.SaveDraft,
            new SaveDraftOperation(MailRequest(settings.EmailAddress, "Neutral Gmail draft"), "Drafts"));
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.MarkRead,
            new MarkReadMailOperation(location, IsRead: true),
            "local-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Flag,
            new FlagMailOperation(location, IsFlagged: true),
            "local-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Archive,
            new ArchiveMailOperation(location, "Archive"),
            "local-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Move,
            new MoveMailOperation(location, "Label_Project"),
            "local-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.ApplyLabel,
            new LabelMailOperation(location, "Label_Project", "Project"),
            "local-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.RemoveLabel,
            new LabelMailOperation(location, "Label_Old", "Old"),
            "local-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Delete,
            new DeleteMailOperation(location, Permanent: false),
            "local-1");

        var replay = await service.ReplayQueuedOperationsAsync(settings, 20, CancellationToken.None);
        var pending = await fixture.Store.GetPendingOperationsAsync(20, CancellationToken.None);

        Assert.Equal(9, replay.Succeeded);
        Assert.Empty(pending);
        Assert.Equal("Neutral Gmail send", Assert.Single(client.Sent).Subject);
        Assert.Equal("Neutral Gmail draft", Assert.Single(client.Drafts).Subject);
        Assert.Equal(6, client.LabelMutations.Count);
        Assert.Contains(client.LabelMutations, mutation =>
            mutation.MessageId == "gmail-provider-1" && mutation.RemoveLabelIds.Contains("UNREAD"));
        Assert.Contains(client.LabelMutations, mutation =>
            mutation.MessageId == "gmail-provider-1" && mutation.AddLabelIds.Contains("STARRED"));
        Assert.Contains(client.LabelMutations, mutation =>
            mutation.MessageId == "gmail-provider-1" && mutation.RemoveLabelIds.Contains("INBOX"));
        Assert.Contains(client.LabelMutations, mutation =>
            mutation.MessageId == "gmail-provider-1" && mutation.AddLabelIds.Contains("Label_Project"));
        Assert.Contains(client.LabelMutations, mutation =>
            mutation.MessageId == "gmail-provider-1" && mutation.AddLabelIds.Contains("Label_Project"));
        Assert.Contains(client.LabelMutations, mutation =>
            mutation.MessageId == "gmail-provider-1" && mutation.RemoveLabelIds.Contains("Label_Old"));
        Assert.Equal("gmail-provider-1", Assert.Single(client.Trashed));
    }

    [Fact]
    public async Task Graph_replays_provider_neutral_queue_payloads()
    {
        using var fixture = ProviderFixture.Create("tapal.graph.token");
        var settings = await fixture.ProvisionGraphAsync(
            new GraphAccountSettings(
                AccountId: "acct-graph-neutral",
                DisplayName: "Outlook",
                EmailAddress: "reader@outlook.com",
                CredentialSecretName: "tapal.graph.token",
                MaxMessagesPerFolder: 25));
        var client = new FakeGraphClient
        {
            EmailAddress = settings.EmailAddress,
            TenantId = settings.MicrosoftPrincipal!.TenantId,
            UserObjectId = settings.MicrosoftPrincipal.UserObjectId
        };
        client.Messages["graph-provider-1"] = GraphMessage(
            "graph-provider-1",
            "inbox",
            ["cat-existing"]);
        var service = new GraphMailSyncService(
            client,
            fixture.Store,
            fixture.SecretStore,
            queueCreationIdentityIssuer: fixture.ConfigStore);
        var location = new RemoteMessageLocation("inbox", "graph-provider-1");
        await fixture.SeedLocalMessageAsync(settings.AccountId, "local-graph-1", "graph-provider-1", "inbox");

        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Send,
            MailRequest(settings.EmailAddress, "Neutral Graph send"));
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.SaveDraft,
            new SaveDraftOperation(MailRequest(settings.EmailAddress, "Neutral Graph draft"), "drafts"));
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Move,
            new MoveMailOperation(location, "archive"),
            "local-graph-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Archive,
            new ArchiveMailOperation(location, "archive"),
            "local-graph-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.MarkRead,
            new MarkReadMailOperation(location, IsRead: true),
            "local-graph-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Flag,
            new FlagMailOperation(location, IsFlagged: false),
            "local-graph-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.ApplyLabel,
            new LabelMailOperation(location, "cat-work", "Work"),
            "local-graph-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.RemoveLabel,
            new LabelMailOperation(location, "cat-existing", "Existing"),
            "local-graph-1");
        await EnqueueProviderNeutralAsync(
            fixture.ConfigStore,
            fixture.Store,
            settings.AccountId,
            MessageOperationKind.Delete,
            new DeleteMailOperation(location, Permanent: true),
            "local-graph-1");

        var replay = await service.ReplayQueuedOperationsAsync(settings, 20, CancellationToken.None);
        var pending = await fixture.Store.GetPendingOperationsAsync(20, CancellationToken.None);

        Assert.Equal(9, replay.Succeeded);
        Assert.Empty(pending);
        Assert.Equal("Neutral Graph send", Assert.Single(client.Sent).Subject);
        Assert.Equal("Neutral Graph draft", Assert.Single(client.Drafts).Subject);
        Assert.Equal(2, client.Moves.Count);
        Assert.All(client.Moves, move => Assert.Equal("graph-provider-1", move.MessageId));
        Assert.Equal("archive", client.Moves[0].DestinationFolderId);
        Assert.Equal("archive", client.Moves[1].DestinationFolderId);
        Assert.Equal("graph-provider-1", Assert.Single(client.ReadSets).MessageId);
        Assert.True(client.ReadSets.Single().IsRead);
        Assert.Equal("graph-provider-1", Assert.Single(client.FlagSets).MessageId);
        Assert.False(client.FlagSets.Single().IsFlagged);
        Assert.Equal("graph-provider-1", Assert.Single(client.Deletes).MessageId);
        Assert.True(client.Deletes.Single().Permanent);
        Assert.Equal(2, client.CategoryUpdates.Count);
        Assert.Contains("cat-work", client.CategoryUpdates[0].Categories);
        Assert.Contains("cat-existing", client.CategoryUpdates[0].Categories);
        Assert.Contains("cat-work", client.CategoryUpdates[1].Categories);
        Assert.DoesNotContain("cat-existing", client.CategoryUpdates[1].Categories);
    }

    private static GmailDraftRequest GmailDraft(string subject) =>
        new(
            From: "reader@gmail.com",
            To: ["target@example.com"],
            Cc: [],
            Bcc: [],
            Subject: subject,
            PlainTextBody: "Body",
            HtmlBody: null,
            Attachments: []);

    private static GraphDraftRequest GraphDraft(string subject) =>
        new(
            From: "reader@outlook.com",
            To: ["target@example.com"],
            Cc: [],
            Bcc: [],
            Subject: subject,
            PlainTextBody: "Body",
            HtmlBody: null,
            Attachments: []);

    private static GraphMessage GraphMessage(
        string id,
        string folderId,
        IReadOnlyList<string> categoryIds) =>
        new(
            Summary: new GraphMessageSummary(
                Id: id,
                FolderId: folderId,
                ConversationId: "conversation-neutral",
                From: "sender@example.com",
                To: ["reader@outlook.com"],
                Cc: [],
                Subject: "Graph neutral category message",
                BodyPreview: "Category replay body",
                Date: DateTimeOffset.Parse("2026-05-22T13:00:00Z"),
                IsRead: true,
                IsFlagged: false,
                HasAttachments: false,
                CategoryIds: categoryIds),
            PlainTextBody: "Category replay body",
            HtmlBody: null,
            RawMime: Encoding.UTF8.GetBytes("Subject: Graph neutral category message\r\n\r\nCategory replay body"),
            Parts: [],
            Attachments: []);

    private static SendMailRequest MailRequest(string from, string subject) =>
        new(
            From: from,
            To: ["target@example.com"],
            Cc: [],
            Bcc: [],
            Subject: subject,
            PlainTextBody: "Body",
            HtmlBody: null,
            Attachments: []);

    private static string DecodeBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - padded.Length % 4) % 4), '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    private static string EncodeBase64Url(byte[] value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static ProviderOperationFallbackCriteria ExactFallbackCriteria()
    {
        var attemptedAt = DateTimeOffset.Parse("2026-07-11T10:10:00Z");
        var operation = new QueuedMailOperation(
            "send-exact-http-fallback",
            MessageOperationKind.Send,
            "acct",
            null,
            attemptedAt.AddMinutes(-1),
            ProviderNeutralMailOperationPayloads.Serialize(
                MessageOperationKind.Send,
                MailRequest("reader@example.com", "Fallback fingerprint")),
            AttemptCount: 1,
            LastAttemptAt: attemptedAt);
        Assert.True(ProviderOperationFallbackFingerprint.TryCreate(operation, out var criteria));
        return criteria;
    }

    private static byte[] ExactFallbackMime() =>
        Encoding.UTF8.GetBytes(
            "From: reader@example.com\r\n" +
            "To: target@example.com\r\n" +
            "Subject: Fallback fingerprint\r\n" +
            "Date: Sat, 11 Jul 2026 10:10:00 +0000\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "Content-Transfer-Encoding: 8bit\r\n\r\n" +
            "Body\r\n");

    private static ProviderOperationFallbackCriteria FallbackCriteria() =>
        new(
            "reader@example.com",
            "Fallback fingerprint",
            DateTimeOffset.Parse("2026-07-11T10:00:00Z"),
            DateTimeOffset.Parse("2026-07-11T10:20:00Z"),
            new string('0', 64));

    private static Task EnqueueProviderNeutralAsync(
        AccountConfigurationStore configStore,
        SqliteLocalMailStore store,
        string accountId,
        MessageOperationKind kind,
        object payload,
        string? messageId = null) =>
        IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            configStore,
            store,
            new QueuedMailOperation(
                Id: $"{kind.ToString().ToLowerInvariant()}-neutral-{Guid.NewGuid():N}",
                Kind: kind,
                AccountId: accountId,
                MessageId: messageId,
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(kind, payload),
                AttemptCount: 0),
            CancellationToken.None);

    private sealed class ProviderFixture : IDisposable
    {
        private static readonly MicrosoftOAuthPrincipal DefaultGraphPrincipal = new(
            "11111111-2222-3333-4444-555555555555",
            "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0");

        private ProviderFixture(
            string root,
            LocalDevelopmentPlatformServices platform,
            SqliteLocalMailStore store,
            AccountConfigurationStore configStore)
        {
            Root = root;
            Platform = platform;
            Store = store;
            ConfigStore = configStore;
        }

        public string Root { get; }

        public LocalDevelopmentPlatformServices Platform { get; }

        public SqliteLocalMailStore Store { get; }

        public AccountConfigurationStore ConfigStore { get; }

        public ISecretStore SecretStore => Platform.SecretStore;

        public static ProviderFixture Create(string secretName)
        {
            var root = Directory.CreateTempSubdirectory("tapal-native-provider-tests-").FullName;
            var platform = new LocalDevelopmentPlatformServices(root);
            platform.SecretStore.SaveAsync(secretName, "access-token", CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            store.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            var configStore = new AccountConfigurationStore(platform, store);
            return new ProviderFixture(root, platform, store, configStore);
        }

        public async Task<GmailAccountSettings> ProvisionGmailAsync(
            GmailAccountSettings settings,
            GoogleOAuthPrincipal? principal = null)
        {
            var (_, admitted) = await IntegrationAccountAdmissionHelper.ProvisionGmailAccountAsync(
                Platform,
                Store,
                settings,
                principal: principal,
                existingConfigStore: ConfigStore);
            return admitted;
        }

        public async Task<GraphAccountSettings> ProvisionGraphAsync(
            GraphAccountSettings settings,
            MicrosoftOAuthPrincipal? principal = null)
        {
            var (_, admitted) = await IntegrationAccountAdmissionHelper.ProvisionGraphAccountAsync(
                Platform,
                Store,
                settings,
                principal: principal ?? DefaultGraphPrincipal,
                existingConfigStore: ConfigStore);
            return admitted;
        }

        public async Task SeedLocalMessageAsync(
            string accountId,
            string localMessageId,
            string providerMessageId,
            string folderProviderPath = "INBOX",
            string subject = "Seeded message")
        {
            var folderId = $"{accountId}-folder-{folderProviderPath}";
            await Store.UpsertFoldersAsync(
                [new MailFolder(folderId, accountId, folderProviderPath, WellKnownFolder.Inbox, folderProviderPath, 1, 1)],
                CancellationToken.None);
            await Store.UpsertProviderMessageSummariesAsync(
                [
                    new ProviderMessageSnapshot(
                        new MailMessageSummary(
                            localMessageId,
                            accountId,
                            folderId,
                            "sender@example.com",
                            ["reader@example.com"],
                            [],
                            subject,
                            subject,
                            DateTimeOffset.UtcNow,
                            IsRead: false,
                            IsFlagged: false,
                            HasAttachments: false,
                            ThreadId: null,
                            ProviderMessageId: providerMessageId),
                        new RemoteMessageLocation(folderProviderPath, providerMessageId))
                ],
                CancellationToken.None);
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

    private sealed class CapturingMailHttpHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode statusCode;
        private readonly string responseBody;

        public CapturingMailHttpHandler(HttpStatusCode statusCode, string responseBody)
        {
            this.statusCode = statusCode;
            this.responseBody = responseBody;
        }

        public string Body { get; private set; } = string.Empty;

        public Uri? RequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode)
            {
                RequestMessage = request,
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class SequencedMailHttpHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> responses = new(responses);

        public List<Uri> RequestUris { get; } = [];

        public static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

        public static HttpResponseMessage Bytes(byte[] body, string contentType) =>
            new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType) }
                }
            };

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            if (responses.Count == 0)
            {
                throw new InvalidOperationException("The provider client issued more HTTP requests than the test expected.");
            }

            var response = responses.Dequeue();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class FakeGmailClient :
        IGmailApiClient,
        IGmailOperationReconciliationClient,
        IGmailOperationStateClient,
        IGmailMailboxIdentityObservationClient,
        IGmailGoogleSubjectObservationClient,
        IGmailRawMimeClient
    {
        public string EmailAddress { get; init; } = "reader@gmail.com";

        public string GoogleSubject { get; init; } = "google-sub-default";

        public IReadOnlyList<GmailLabel> Labels { get; init; } = [];

        public Dictionary<string, IReadOnlyList<GmailMessageSummary>> SummariesByLabel { get; } = [];

        public Dictionary<string, GmailMessage> Messages { get; } = [];

        public HashSet<string> MissingMessageIds { get; } = new(StringComparer.Ordinal);

        public List<GmailDraftRequest> Sent { get; } = [];

        public List<string> SendAccessTokens { get; } = [];

        public List<GmailDraftRequest> Drafts { get; } = [];

        public List<GmailLabelMutation> LabelMutations { get; } = [];

        public List<string> Trashed { get; } = [];

        public List<(string LabelId, string? SearchQuery)> SearchRequests { get; } = [];

        public bool FailNextSendWithRateLimit { get; set; }

        public bool LoseNextSendResponse { get; set; }

        public string? RejectedAccessToken { get; init; }

        public bool RejectAllAccessTokens { get; init; }

        public bool BlockSend { get; init; }

        public bool ReportOperationIdentityPresent { get; set; }

        public bool FailStateReads { get; set; }

        public int FallbackExactMatchCount { get; set; }

        public bool FallbackSearchComplete { get; set; } = true;

        public ProviderOperationFallbackCriteria? LastFallbackCriteria { get; private set; }

        public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<GmailLabel>> ListLabelsAsync(
            GmailAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(Labels);

        public Task<IReadOnlyList<GmailMessageSummary>> ListMessageSummariesAsync(
            GmailAccountSettings settings,
            string accessToken,
            string labelId,
            int limit,
            string? searchQuery,
            CancellationToken cancellationToken)
        {
            SearchRequests.Add((labelId, searchQuery));
            var summaries = SummariesByLabel.TryGetValue(labelId, out var labelSummaries)
                ? labelSummaries.Take(limit).ToArray()
                : [];
            return Task.FromResult<IReadOnlyList<GmailMessageSummary>>(summaries);
        }

        public Task<GmailMessage?> GetMessageAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Messages.GetValueOrDefault(messageId));

        public Task<GmailRawMimeContent> GetRawMimeAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (!Messages.TryGetValue(messageId, out var message))
            {
                throw new ProviderMessageNotFoundException("gmail", "Gmail");
            }

            var rawBytes = message.Attachments.Count > 0 || message.RawMime.Length == 0
                ? IntegrationAccountAdmissionHelper.BuildRawMimeBytes(
                    string.IsNullOrWhiteSpace(message.Summary.From) ? settings.EmailAddress : message.Summary.From,
                    message.Summary.To.FirstOrDefault() ?? settings.EmailAddress,
                    message.Summary.Subject,
                    message.PlainTextBody,
                    message.Attachments.Select(attachment => (attachment.FileName, attachment.ContentType, attachment.Content)).ToArray())
                : message.RawMime.ToArray();
            return Task.FromResult(new GmailRawMimeContent(messageId, rawBytes));
        }

        public Task<GmailMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GmailMailboxIdentityObservation(
                GmailMailboxIdentityObservationOutcome.Observed,
                EmailAddress,
                GmailMailboxIdentityObservationIssue.None));

        public Task<GmailGoogleSubjectObservation> ObserveGoogleSubjectAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GmailGoogleSubjectObservation(
                GmailMailboxIdentityObservationOutcome.Observed,
                GoogleSubject,
                GmailMailboxIdentityObservationIssue.None));

        public Task<GmailMessageState> GetMessageStateAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (FailStateReads)
            {
                throw new IOException("Provider state is temporarily unavailable.");
            }

            return Task.FromResult(Messages.TryGetValue(messageId, out var message)
                ? new GmailMessageState(true, message.Summary.LabelIds)
                : new GmailMessageState(false, []));
        }

        public async Task<GmailSendResult> SendAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailDraftRequest request,
            CancellationToken cancellationToken)
        {
            SendAccessTokens.Add(accessToken);
            if (RejectAllAccessTokens || string.Equals(accessToken, RejectedAccessToken, StringComparison.Ordinal))
            {
                throw new ProviderAuthenticationRejectedException("gmail", "Gmail");
            }

            if (FailNextSendWithRateLimit)
            {
                FailNextSendWithRateLimit = false;
                throw new GmailRateLimitException(TimeSpan.FromSeconds(30));
            }

            if (BlockSend)
            {
                SendEntered.TrySetResult();
                await AllowSend.Task.WaitAsync(cancellationToken);
            }

            Sent.Add(request);
            if (LoseNextSendResponse)
            {
                LoseNextSendResponse = false;
                throw new IOException("Connection closed after Gmail accepted the request.");
            }

            return new GmailSendResult(true, $"sent-{Sent.Count}", DateTimeOffset.UtcNow);
        }

        public Task<string> CreateDraftAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailDraftRequest request,
            CancellationToken cancellationToken)
        {
            Drafts.Add(request);
            return Task.FromResult($"draft-{Drafts.Count}");
        }

        public Task ModifyLabelsAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailLabelMutation mutation,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(mutation.MessageId))
            {
                throw new ProviderMessageNotFoundException("gmail", "Gmail");
            }

            LabelMutations.Add(mutation);
            return Task.CompletedTask;
        }

        public Task TrashAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(messageId))
            {
                throw new ProviderMessageNotFoundException("gmail", "Gmail");
            }

            Trashed.Add(messageId);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(messageId))
            {
                throw new ProviderMessageNotFoundException("gmail", "Gmail");
            }

            return Task.CompletedTask;
        }

        public Task<bool> ContainsOperationIdentityAsync(
            GmailAccountSettings settings,
            string accessToken,
            string operationIdentity,
            MessageOperationKind kind,
            CancellationToken cancellationToken) =>
            Task.FromResult(ReportOperationIdentityPresent);

        public Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
            GmailAccountSettings settings,
            string accessToken,
            ProviderOperationFallbackCriteria criteria,
            MessageOperationKind kind,
            CancellationToken cancellationToken)
        {
            LastFallbackCriteria = criteria;
            return Task.FromResult(new ProviderOperationFallbackMatchResult(
                FallbackExactMatchCount,
                FallbackSearchComplete));
        }
    }

    private sealed class FakeGraphClient :
        IGraphMailClient,
        IGraphOperationReconciliationClient,
        IGraphOperationStateClient,
        IGraphMailboxIdentityObservationClient,
        IGraphTenantUserObservationClient,
        IGraphRawMimeClient
    {
        public string EmailAddress { get; init; } = "reader@outlook.com";

        public string TenantId { get; init; } = "11111111-2222-3333-4444-555555555555";

        public string UserObjectId { get; init; } = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        public IReadOnlyList<GraphMailFolder> Folders { get; init; } = [];

        public IReadOnlyList<GraphCategory> Categories { get; init; } = [];

        public Dictionary<string, IReadOnlyList<GraphMessageSummary>> SummariesByFolder { get; } = [];

        public Dictionary<string, GraphMessage> Messages { get; } = [];

        public HashSet<string> MissingMessageIds { get; } = new(StringComparer.Ordinal);

        public List<GraphDraftRequest> Sent { get; } = [];

        public List<string> SendAccessTokens { get; } = [];

        public List<GraphDraftRequest> Drafts { get; } = [];

        public List<GraphMoveOperation> Moves { get; } = [];

        public List<GraphReadOperation> ReadSets { get; } = [];

        public List<GraphFlagOperation> FlagSets { get; } = [];

        public List<GraphCategoryUpdateOperation> CategoryUpdates { get; } = [];

        public List<GraphDeleteOperation> Deletes { get; } = [];

        public List<(string FolderId, GraphMessageQuery? Query)> MessageQueries { get; } = [];

        public bool LoseNextSendResponse { get; set; }

        public string? RejectedAccessToken { get; init; }

        public bool ReportOperationIdentityPresent { get; set; }

        public int FallbackExactMatchCount { get; set; }

        public bool FallbackSearchComplete { get; set; } = true;

        public ProviderOperationFallbackCriteria? LastFallbackCriteria { get; private set; }

        public Task<IReadOnlyList<GraphMailFolder>> ListFoldersAsync(
            GraphAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(Folders);

        public Task<IReadOnlyList<GraphCategory>> ListCategoriesAsync(
            GraphAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(Categories);

        public Task<IReadOnlyList<GraphMessageSummary>> ListMessagesAsync(
            GraphAccountSettings settings,
            string accessToken,
            string folderId,
            int limit,
            GraphMessageQuery? query,
            CancellationToken cancellationToken)
        {
            MessageQueries.Add((folderId, query));
            var summaries = SummariesByFolder.TryGetValue(folderId, out var folderSummaries)
                ? folderSummaries.Take(limit).ToArray()
                : [];
            return Task.FromResult<IReadOnlyList<GraphMessageSummary>>(summaries);
        }

        public Task<GraphMessage?> GetMessageAsync(
            GraphAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Messages.GetValueOrDefault(messageId));

        public Task<GraphRawMimeContent> GetRawMimeAsync(
            GraphAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (!Messages.TryGetValue(messageId, out var message))
            {
                throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
            }

            var rawBytes = message.Attachments.Count > 0 || message.RawMime.Length == 0
                ? IntegrationAccountAdmissionHelper.BuildRawMimeBytes(
                    string.IsNullOrWhiteSpace(message.Summary.From) ? settings.EmailAddress : message.Summary.From,
                    message.Summary.To.FirstOrDefault() ?? settings.EmailAddress,
                    message.Summary.Subject,
                    message.PlainTextBody,
                    message.Attachments.Select(attachment => (attachment.FileName, attachment.ContentType, attachment.Content)).ToArray())
                : message.RawMime.ToArray();
            return Task.FromResult(new GraphRawMimeContent(messageId, rawBytes));
        }

        public Task<GraphMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GraphMailboxIdentityObservation(
                GraphMailboxIdentityObservationOutcome.Observed,
                UserObjectId,
                EmailAddress,
                EmailAddress,
                GraphMailboxIdentityObservationIssue.None));

        public Task<GraphTenantUserObservation> ObserveTenantUserAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GraphTenantUserObservation(
                TenantId,
                UserObjectId,
                GraphTenantUserObservationIssue.None));

        public Task<GraphMessageState> GetMessageStateAsync(
            GraphAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Messages.TryGetValue(messageId, out var message)
                ? new GraphMessageState(
                    true,
                    message.Summary.FolderId,
                    message.Summary.IsRead,
                    message.Summary.IsFlagged,
                    message.Summary.CategoryIds)
                : new GraphMessageState(false, null, false, false, []));

        public Task<GraphSendResult> SendAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDraftRequest request,
            CancellationToken cancellationToken)
        {
            SendAccessTokens.Add(accessToken);
            if (string.Equals(accessToken, RejectedAccessToken, StringComparison.Ordinal))
            {
                throw new ProviderAuthenticationRejectedException("microsoft-graph", "Microsoft Graph");
            }

            Sent.Add(request);
            if (LoseNextSendResponse)
            {
                LoseNextSendResponse = false;
                throw new IOException("Connection closed after Microsoft Graph accepted the request.");
            }

            return Task.FromResult(new GraphSendResult(Accepted: true, ObservedAt: DateTimeOffset.UtcNow));
        }

        public Task<string> CreateDraftAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDraftRequest request,
            CancellationToken cancellationToken)
        {
            Drafts.Add(request);
            return Task.FromResult($"draft-{Drafts.Count}");
        }

        public Task MoveAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphMoveOperation operation,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(operation.MessageId))
            {
                throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
            }

            Moves.Add(operation);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDeleteOperation operation,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(operation.MessageId))
            {
                throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
            }

            Deletes.Add(operation);
            return Task.CompletedTask;
        }

        public Task SetReadAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphReadOperation operation,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(operation.MessageId))
            {
                throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
            }

            ReadSets.Add(operation);
            return Task.CompletedTask;
        }

        public Task SetFlagAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphFlagOperation operation,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(operation.MessageId))
            {
                throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
            }

            FlagSets.Add(operation);
            return Task.CompletedTask;
        }

        public Task SetCategoriesAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphCategoryUpdateOperation operation,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(operation.MessageId))
            {
                throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
            }

            CategoryUpdates.Add(operation);
            if (Messages.TryGetValue(operation.MessageId, out var message))
            {
                Messages[operation.MessageId] = message with
                {
                    Summary = message.Summary with { CategoryIds = operation.Categories }
                };
            }

            return Task.CompletedTask;
        }

        public Task<bool> ContainsOperationIdentityAsync(
            GraphAccountSettings settings,
            string accessToken,
            string operationIdentity,
            MessageOperationKind kind,
            CancellationToken cancellationToken) =>
            Task.FromResult(ReportOperationIdentityPresent);

        public Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
            GraphAccountSettings settings,
            string accessToken,
            ProviderOperationFallbackCriteria criteria,
            MessageOperationKind kind,
            CancellationToken cancellationToken)
        {
            LastFallbackCriteria = criteria;
            return Task.FromResult(new ProviderOperationFallbackMatchResult(
                FallbackExactMatchCount,
                FallbackSearchComplete));
        }
    }

    private sealed class RotatingAccessTokenProvider(
        string initialAccessToken,
        string refreshedAccessToken) : IOAuthAccessTokenProvider
    {
        public int RefreshCalls { get; private set; }

        public Task<string> GetAccessTokenAsync(
            string providerId,
            string credentialSecretName,
            CancellationToken cancellationToken) =>
            Task.FromResult(initialAccessToken);

        public Task<string> RefreshRejectedAccessTokenAsync(
            string providerId,
            string credentialSecretName,
            string rejectedAccessToken,
            CancellationToken cancellationToken)
        {
            RefreshCalls++;
            Assert.Equal(initialAccessToken, rejectedAccessToken);
            return Task.FromResult(refreshedAccessToken);
        }
    }
}
