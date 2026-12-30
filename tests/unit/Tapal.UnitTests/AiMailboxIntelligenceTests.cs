using Tapal.Ai;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class AiMailboxIntelligenceTests
{
    // Other opt-ins must not override the Assistant's service-boundary off switch.
    private static AiAnalysisOptions DisabledOptions =>
        AiAnalysisOptions.LocalOnly with
        {
            IsEnabled = false,
            UseLocalEmbeddings = true,
            AllowCloudConnectors = true,
            Limit = 200
        };

    [Fact]
    public async Task Disabled_overview_returns_empty_disabled_state_without_accessing_dependencies()
    {
        var dependencies = new DisabledBoundaryDependencies();

        var result = await dependencies.CreateService().GetOverviewAsync(
            DisabledOptions, CancellationToken.None);

        Assert.False(result.Options.IsEnabled);
        Assert.False(result.Connector.IsEnabled);
        Assert.False(result.EmbeddingIndex.IsEnabled);
        Assert.Equal(0, result.EmbeddingIndex.IndexedMessageCount);
        Assert.Equal(0, result.EmbeddingIndex.Dimensions);
        Assert.Equal(0, result.Digest.MessageCount);
        Assert.Equal(0, result.Digest.UnreadCount);
        Assert.Equal(0, result.Digest.FlaggedCount);
        Assert.Equal(0, result.Digest.NeedsReplyCount);
        Assert.Equal(0, result.Digest.NewsletterCount);
        Assert.Equal(0, result.Digest.MeetingCount);
        Assert.Contains("Assistant suggestions are off", result.Digest.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.FeaturedThread);
        Assert.Empty(result.PriorityInbox);
        Assert.Empty(result.FollowUps);
        Assert.Empty(result.UnsubscribeSuggestions);
        Assert.Empty(result.MeetingExtractions);
        dependencies.AssertUntouched();
    }

    [Fact]
    public async Task Disabled_thread_summary_returns_null_without_accessing_dependencies()
    {
        var dependencies = new DisabledBoundaryDependencies();

        // A real-looking identifier must reach the disabled guard, not the empty-input guard.
        var result = await dependencies.CreateService().SummarizeThreadAsync(
            "thread-launch", DisabledOptions, CancellationToken.None);

        Assert.Null(result);
        dependencies.AssertUntouched();
    }

    [Theory]
    [InlineData(AiWorkflowKind.SummarizeInbox)]
    [InlineData(AiWorkflowKind.PrepareReply)]
    [InlineData(AiWorkflowKind.DraftReply)]
    [InlineData(AiWorkflowKind.TriageInbox)]
    [InlineData(AiWorkflowKind.CleanNewsletters)]
    [InlineData(AiWorkflowKind.ExtractTasks)]
    [InlineData(AiWorkflowKind.MeetingPrep)]
    [InlineData(AiWorkflowKind.FollowUpReminders)]
    [InlineData(AiWorkflowKind.DetectVip)]
    [InlineData(AiWorkflowKind.InboxZeroCoach)]
    public async Task Disabled_workflows_preserve_kind_but_do_no_analysis(AiWorkflowKind kind)
    {
        var dependencies = new DisabledBoundaryDependencies();

        var result = await dependencies.CreateService().RunWorkflowAsync(
            new AiWorkflowRequest(kind, "msg-action", Limit: 200),
            DisabledOptions, CancellationToken.None);

        Assert.Equal(kind, result.Kind);
        Assert.Equal(AiActionDisposition.SuggestOnly, result.Disposition);
        Assert.Equal(0, result.ConfidencePercent);
        Assert.Contains("disabled", result.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("disabled", result.Explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Enable local Assistant suggestions", result.Summary, StringComparison.Ordinal);
        Assert.Empty(result.Suggestions);
        Assert.Empty(result.SourceMessageIds);
        Assert.Empty(result.SourceMessages);
        dependencies.AssertUntouched();
    }

    [Fact]
    public async Task Disabled_semantic_search_does_not_query_mail_or_generate_vectors_despite_embedding_opt_in()
    {
        var dependencies = new DisabledBoundaryDependencies();

        var result = await dependencies.CreateService().SearchSemanticAsync(
            new AiSemanticSearchRequest("launch approval", RebuildIndex: true),
            DisabledOptions, CancellationToken.None);

        Assert.Equal("launch approval", result.Query);
        Assert.Empty(result.Hits);
        Assert.Contains("Enable local Assistant suggestions", result.IndexStatus, StringComparison.Ordinal);
        dependencies.AssertUntouched();
    }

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

    private sealed class DisabledBoundaryDependencies :
        IMailQueryService, IPersonalInformationService, IAiTextConnector, IAiEmbeddingGenerator
    {
        private int mailQueries;
        private int personalInformationCalls;
        private int textGenerations;
        private int embeddingGenerations;

        // Metadata access is not generation. An enabled cloud descriptor also makes
        // returning an unmodified connector state detectable in the overview test.
        public AiConnectorDescriptor Descriptor { get; } =
            new(AiConnectorKind.CloudLlm, "Forbidden analysis connector", SendsMailContentOffDevice: true, IsEnabled: true);

        public int Dimensions => 16;

        public AiMailboxIntelligenceService CreateService() => new(this, this, this, this);

        public void AssertUntouched()
        {
            // These counters also catch calls whose exceptions were swallowed.
            Assert.Equal(0, mailQueries);
            Assert.Equal(0, personalInformationCalls);
            Assert.Equal(0, textGenerations);
            Assert.Equal(0, embeddingGenerations);
        }

        private Exception MailQueryWasCalled()
        {
            mailQueries++;
            return new InvalidOperationException("Disabled Assistant accessed a mail query.");
        }

        private Exception PersonalInformationWasCalled()
        {
            personalInformationCalls++;
            return new InvalidOperationException("Disabled Assistant accessed personal information.");
        }

        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? accountId, CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? accountId, CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string messageId, CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(string accountId, string folderId, PageRequest page, CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task<MailMessage?> ReadMessageAsync(string messageId, CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task<PageResult<MailMessageSummary>> SearchAsync(MailSearchQuery query, PageRequest page, CancellationToken cancellationToken) =>
            throw MailQueryWasCalled();

        public Task UpsertContactsAsync(IReadOnlyList<Contact> contacts, CancellationToken cancellationToken) =>
            throw PersonalInformationWasCalled();

        public Task DeleteContactsAsync(IReadOnlyList<string> contactIds, CancellationToken cancellationToken) =>
            throw PersonalInformationWasCalled();

        public Task<PageResult<Contact>> ListContactsAsync(ContactQuery query, PageRequest page, CancellationToken cancellationToken) =>
            throw PersonalInformationWasCalled();

        public Task<ContactCard?> GetContactCardAsync(string emailAddress, CancellationToken cancellationToken) =>
            throw PersonalInformationWasCalled();

        public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEvent> events, CancellationToken cancellationToken) =>
            throw PersonalInformationWasCalled();

        public Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(CalendarEventQuery query, PageRequest page, CancellationToken cancellationToken) =>
            throw PersonalInformationWasCalled();

        public Task DeleteCalendarEventAsync(string eventId, CancellationToken cancellationToken) =>
            throw PersonalInformationWasCalled();

        public Task<AiTextGenerationResult> GenerateAsync(AiTextGenerationRequest request, CancellationToken cancellationToken)
        {
            textGenerations++;
            throw new InvalidOperationException("Disabled Assistant invoked text generation.");
        }

        public Task<IReadOnlyList<float>> GenerateAsync(string text, CancellationToken cancellationToken)
        {
            embeddingGenerations++;
            throw new InvalidOperationException("Disabled Assistant invoked embedding generation.");
        }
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
            var actionMessage = Message(
                "msg-action",
                "maya@example.com",
                "Please review launch plan",
                "Please review the launch plan before Friday and reply with approval.",
                unread: true,
                flagged: true,
                thread: "thread-launch",
                minutesAgo: 10);
            await Store.UpsertMessageSummariesAsync(
                [
                    actionMessage,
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
            await Store.UpsertMessageAsync(
                new MailMessage(
                    actionMessage,
                    actionMessage.BodyPreview,
                    null,
                    [],
                    [],
                    IsBodyTruncated: false),
                string.Empty,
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
