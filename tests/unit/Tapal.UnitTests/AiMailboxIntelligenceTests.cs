using Tapal.Ai;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class AiMailboxIntelligenceTests
{
    [Fact]
    public async Task Ai_overview_builds_local_priority_digest_and_opt_in_embedding_index()
    {
        using var fixture = AiStoreFixture.Create();
        await fixture.SeedAsync();
        var service = fixture.BuildAiService();

        var overview = await service.GetOverviewAsync(
            AiAnalysisOptions.LocalOnly with { UseLocalEmbeddings = true, Limit = 20 },
            CancellationToken.None);

        Assert.False(overview.Connector.SendsMailContentOffDevice);
        Assert.True(overview.EmbeddingIndex.IsEnabled);
        Assert.True(overview.EmbeddingIndex.IndexedMessageCount >= 3);
        Assert.NotEmpty(overview.PriorityInbox);
        Assert.NotEmpty(overview.FollowUps);
        Assert.NotEmpty(overview.UnsubscribeSuggestions);
        Assert.NotEmpty(overview.MeetingExtractions);
        Assert.Contains("recent message", overview.Digest.Summary, StringComparison.OrdinalIgnoreCase);
        var topPriority = overview.PriorityInbox[0];
        Assert.InRange(topPriority.ConfidencePercent, 50, 95);
        Assert.NotEmpty(topPriority.SuggestedAction);
        Assert.Contains(topPriority.SourceMessages, source => source.MessageId == topPriority.Message.Id);
    }

    [Fact]
    public async Task Ai_workflows_return_suggestions_without_executing_mail_actions()
    {
        using var fixture = AiStoreFixture.Create();
        await fixture.SeedAsync();
        var service = fixture.BuildAiService();

        var reply = await service.RunWorkflowAsync(
            new AiWorkflowRequest(AiWorkflowKind.PrepareReply, "msg-action"),
            AiAnalysisOptions.LocalOnly,
            CancellationToken.None);
        var cleanup = await service.RunWorkflowAsync(
            new AiWorkflowRequest(AiWorkflowKind.CleanNewsletters),
            AiAnalysisOptions.LocalOnly,
            CancellationToken.None);

        Assert.Equal(AiActionDisposition.SuggestOnly, reply.Disposition);
        Assert.Equal(AiActionDisposition.RequiresApproval, cleanup.Disposition);
        Assert.Contains(reply.Suggestions, item => item.Contains("sending still requires", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(cleanup.SourceMessageIds);
        Assert.InRange(reply.ConfidencePercent, 1, 100);
        Assert.Contains("selected message", reply.Explanation, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(reply.SuggestedAction);
        Assert.Contains(reply.SourceMessages, source => source.MessageId == "msg-action");
        Assert.InRange(cleanup.ConfidencePercent, 1, 100);
        Assert.Contains(cleanup.SourceMessages, source => source.MessageId == "msg-newsletter");
    }

    [Fact]
    public async Task Additional_local_workflows_cover_triage_drafts_vips_and_inbox_zero()
    {
        using var fixture = AiStoreFixture.Create();
        await fixture.SeedAsync();
        var service = fixture.BuildAiService();

        var triage = await service.RunWorkflowAsync(
            new AiWorkflowRequest(AiWorkflowKind.TriageInbox),
            AiAnalysisOptions.LocalOnly,
            CancellationToken.None);
        var draft = await service.RunWorkflowAsync(
            new AiWorkflowRequest(AiWorkflowKind.DraftReply, "msg-action"),
            AiAnalysisOptions.LocalOnly,
            CancellationToken.None);
        var vips = await service.RunWorkflowAsync(
            new AiWorkflowRequest(AiWorkflowKind.DetectVip),
            AiAnalysisOptions.LocalOnly,
            CancellationToken.None);
        var inboxZero = await service.RunWorkflowAsync(
            new AiWorkflowRequest(AiWorkflowKind.InboxZeroCoach),
            AiAnalysisOptions.LocalOnly,
            CancellationToken.None);

        Assert.All([triage, draft, vips, inboxZero], result => Assert.Equal(AiActionDisposition.SuggestOnly, result.Disposition));
        Assert.Contains(triage.Suggestions, item =>
            item.Contains("Please review launch plan", StringComparison.OrdinalIgnoreCase) &&
            item.Contains("confidence", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(draft.Suggestions, item => item.Contains("Hi,", StringComparison.Ordinal));
        Assert.Contains("not saved, queued, or sent", draft.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(vips.Suggestions, item => item.Contains("maya@example.com", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(inboxZero.Suggestions, item => item.Contains("priority", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(inboxZero.SourceMessages);
    }

    [Fact]
    public async Task Semantic_search_requires_local_embeddings_and_returns_ephemeral_local_hits()
    {
        using var fixture = AiStoreFixture.Create();
        await fixture.SeedAsync();
        var service = fixture.BuildAiService();

        var suggestionsDisabled = await service.SearchSemanticAsync(
            new AiSemanticSearchRequest("launch approval"),
            AiAnalysisOptions.LocalOnly with { IsEnabled = false },
            CancellationToken.None);

        Assert.Contains("Enable local Assistant suggestions", suggestionsDisabled.IndexStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("Enable local AI suggestions", suggestionsDisabled.IndexStatus, StringComparison.Ordinal);
        Assert.Empty(suggestionsDisabled.Hits);

        var disabled = await service.SearchSemanticAsync(
            new AiSemanticSearchRequest("launch approval"),
            AiAnalysisOptions.LocalOnly,
            CancellationToken.None);

        Assert.Contains("Enable local embeddings", disabled.IndexStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(disabled.Hits);
        Assert.Contains("No mail content", disabled.PrivacyNote, StringComparison.OrdinalIgnoreCase);

        var enabled = await service.SearchSemanticAsync(
            new AiSemanticSearchRequest("launch approval"),
            AiAnalysisOptions.LocalOnly with { UseLocalEmbeddings = true, Limit = 20 },
            CancellationToken.None);

        Assert.Contains("no vectors persisted", enabled.IndexStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No mail content", enabled.PrivacyNote, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(enabled.Hits);
        Assert.Contains(enabled.Hits, hit => hit.Message.Id == "msg-action" && hit.Score > 0);
        Assert.Contains(enabled.Hits, hit => hit.Reason.Contains("vector similarity", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class AiStoreFixture : IDisposable
    {
        private AiStoreFixture(string root, SqliteLocalMailStore store)
        {
            Root = root;
            Store = store;
        }

        private string Root { get; }

        private SqliteLocalMailStore Store { get; }

        public static AiStoreFixture Create()
        {
            var root = Directory.CreateTempSubdirectory("tapal-ai-tests-").FullName;
            var secretStore = new InMemorySecretStore();
            var options = new TapalStoreOptions(
                DatabasePath: Path.Combine(root, "tapal.db"),
                BlobRoot: Path.Combine(root, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true);
            return new AiStoreFixture(root, new SqliteLocalMailStore(options, secretStore));
        }

        public IAiMailboxIntelligenceService BuildAiService() =>
            new AiMailboxIntelligenceService(
                Store,
                new LocalHeuristicTextConnector(),
                new HashingEmbeddingGenerator(),
                Store);

        public async Task SeedAsync()
        {
            await Store.UpsertAccountAsync(
                new MailAccount("acct-1", "Personal", "reader@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await Store.UpsertFoldersAsync(
                [new MailFolder("folder-inbox", "acct-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 2)],
                CancellationToken.None);
            await Store.UpsertMessageSummariesAsync(
                [
                    Message(
                        "msg-action",
                        "maya@example.com",
                        "Please review launch plan",
                        "Please review the launch plan before Friday and reply with approval.",
                        unread: true,
                        flagged: true,
                        thread: "thread-launch",
                        minutesAgo: 10),
                    Message(
                        "msg-newsletter",
                        "newsletter@example.com",
                        "Weekly engineering newsletter",
                        "Newsletter roundup with unsubscribe footer.",
                        unread: false,
                        flagged: false,
                        thread: "thread-newsletter",
                        minutesAgo: 40),
                    Message(
                        "msg-meeting",
                        "ops@example.com",
                        "Design review meeting",
                        "Calendar invite and agenda for tomorrow's review call.",
                        unread: true,
                        flagged: false,
                        thread: "thread-meeting",
                        minutesAgo: 75)
                ],
                CancellationToken.None);
            await Store.UpsertCalendarEventsAsync(
                [
                    new CalendarEvent(
                        "event-1",
                        "event-1",
                        "Launch review",
                        DateTimeOffset.UtcNow.AddDays(1),
                        DateTimeOffset.UtcNow.AddDays(1).AddHours(1),
                        "Video",
                        "maya@example.com",
                        ["reader@example.com", "maya@example.com"])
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

        private static MailMessageSummary Message(
            string id,
            string from,
            string subject,
            string preview,
            bool unread,
            bool flagged,
            string thread,
            int minutesAgo) =>
            new(
                id,
                "acct-1",
                "folder-inbox",
                from,
                ["reader@example.com"],
                [],
                subject,
                preview,
                DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
                !unread,
                flagged,
                false,
                thread);
    }
}
