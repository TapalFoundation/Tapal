using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;

namespace Tapal.Ai;

public interface IAiMailboxIntelligenceService
{
    Task<AiMailboxOverview> GetOverviewAsync(
        AiAnalysisOptions options,
        CancellationToken cancellationToken);

    Task<AiThreadSummary?> SummarizeThreadAsync(
        string threadId,
        AiAnalysisOptions options,
        CancellationToken cancellationToken);

    Task<AiWorkflowResult> RunWorkflowAsync(
        AiWorkflowRequest request,
        AiAnalysisOptions options,
        CancellationToken cancellationToken);

    Task<AiSemanticSearchResult> SearchSemanticAsync(
        AiSemanticSearchRequest request,
        AiAnalysisOptions options,
        CancellationToken cancellationToken);
}

public sealed class AiMailboxIntelligenceService : IAiMailboxIntelligenceService
{
    private const int MaxAnalysisMessages = 200;

    private readonly IMailQueryService queryService;
    private readonly IAiAnalysisPolicy? analysisPolicy;
    private readonly IPersonalInformationService? personalInformationService;
    private readonly IAiTextConnector textConnector;
    private readonly IAiEmbeddingGenerator embeddingGenerator;
    private readonly MailCategorizationService categorizationService = new();

    public AiMailboxIntelligenceService(
        IMailQueryService queryService,
        IAiTextConnector textConnector,
        IAiEmbeddingGenerator embeddingGenerator,
        IPersonalInformationService? personalInformationService = null,
        IAiAnalysisPolicy? analysisPolicy = null)
    {
        this.queryService = queryService;
        this.analysisPolicy = analysisPolicy;
        this.textConnector = textConnector;
        this.embeddingGenerator = embeddingGenerator;
        this.personalInformationService = personalInformationService;
    }

    public async Task<AiMailboxOverview> GetOverviewAsync(
        AiAnalysisOptions options,
        CancellationToken cancellationToken)
    {
        var safeOptions = await ResolveOptionsAsync(options, cancellationToken);
        var connector = textConnector.Descriptor;
        if (!safeOptions.IsEnabled)
        {
            return new AiMailboxOverview(
                connector with { IsEnabled = false },
                safeOptions,
                new AiAccountDigest(0, 0, 0, 0, 0, 0, "Local Assistant suggestions are off."),
                null,
                [], [], [], [],
                new AiEmbeddingIndexSummary(false, 0, 0, "Local Assistant suggestions are off; no index was built."));
        }

        var messages = await FetchRecentMessagesAsync(safeOptions.Limit, cancellationToken);
        var digest = BuildDigest(messages);
        var inboxMessages = await FetchRecentMessagesAsync(
            safeOptions.Limit, cancellationToken, WellKnownFolder.Inbox);
        var priority = BuildPriorityInbox(inboxMessages).Take(10).ToArray();
        var followUps = BuildFollowUps(messages).Take(10).ToArray();
        var unsubscribe = BuildUnsubscribeSuggestions(messages).Take(10).ToArray();
        var meetings = BuildMeetingExtractions(messages).Take(10).ToArray();
        var textAvailable = CanUseTextConnector(safeOptions, connector);
        var featuredThread = textAvailable ? await SummarizeThreadFromMessagesAsync(
            messages
                .Where(message => !string.IsNullOrWhiteSpace(message.ThreadId))
                .GroupBy(message => message.ThreadId!, StringComparer.Ordinal)
                .OrderByDescending(group => group.Count())
                .ThenByDescending(group => group.Max(message => message.Date))
                .FirstOrDefault()
                ?.ToArray() ?? [],
            cancellationToken) : null;
        var embeddingIndex = await BuildEmbeddingIndexAsync(messages, safeOptions, cancellationToken);

        return new AiMailboxOverview(
            connector with { IsEnabled = textAvailable },
            safeOptions,
            digest,
            featuredThread,
            priority,
            followUps,
            unsubscribe,
            meetings,
            embeddingIndex);
    }

    public async Task<AiThreadSummary?> SummarizeThreadAsync(
        string threadId,
        AiAnalysisOptions options,
        CancellationToken cancellationToken)
    {
        if (!options.IsEnabled || string.IsNullOrWhiteSpace(threadId))
        {
            return null;
        }

        var safeOptions = await ResolveOptionsAsync(options, cancellationToken);
        if (!safeOptions.IsEnabled) return null;
        if (!CanUseTextConnector(safeOptions, textConnector.Descriptor)) return null;
        var messages = await FetchRecentMessagesAsync(MaxAnalysisMessages, cancellationToken);
        return await SummarizeThreadFromMessagesAsync(
            messages
                .Where(message => string.Equals(message.ThreadId, threadId, StringComparison.Ordinal))
                .OrderBy(message => message.Date)
                .ToArray(),
            cancellationToken);
    }

    public async Task<AiWorkflowResult> RunWorkflowAsync(
        AiWorkflowRequest request,
        AiAnalysisOptions options,
        CancellationToken cancellationToken)
    {
        var safeOptions = await ResolveOptionsAsync(options, cancellationToken);
        if (!safeOptions.IsEnabled)
        {
            return new AiWorkflowResult(
                request.Kind,
                AiActionDisposition.SuggestOnly,
                "Assistant disabled",
                "Enable local Assistant suggestions before running workflows.",
                [],
                [])
            {
                ConfidencePercent = 0,
                IsEnabled = false,
                Explanation = "No Assistant workflow ran because local Assistant suggestions are disabled.",
                SuggestedAction = "Enable local Assistant suggestions before using workflows"
            };
        }

        if (request.Kind == AiWorkflowKind.SummarizeInbox &&
            !CanUseTextConnector(safeOptions, textConnector.Descriptor))
        {
            return new AiWorkflowResult(
                request.Kind,
                AiActionDisposition.SuggestOnly,
                "Inbox summary unavailable",
                "The active text connector is not permitted for this analysis.",
                [], [])
            {
                ConfidencePercent = 0,
                Explanation = "No mailbox content was sent to the text connector.",
                SuggestedAction = "Use a permitted local text connector"
            };
        }

        var explicitReplyTarget = (request.Kind is AiWorkflowKind.PrepareReply or AiWorkflowKind.DraftReply) &&
            !string.IsNullOrWhiteSpace(request.MessageId);
        var inboxScope = request.Kind is AiWorkflowKind.SummarizeInbox or
            AiWorkflowKind.TriageInbox or AiWorkflowKind.InboxZeroCoach;
        IReadOnlyList<MailMessageSummary> messages = explicitReplyTarget
            ? []
            : await FetchRecentMessagesAsync(
                request.Limit <= 0 ? safeOptions.Limit : request.Limit,
                cancellationToken,
                inboxScope ? WellKnownFolder.Inbox : null);

        return request.Kind switch
        {
            AiWorkflowKind.SummarizeInbox => await SummarizeInboxWorkflowAsync(messages, cancellationToken),
            AiWorkflowKind.PrepareReply => await PrepareReplyWorkflowAsync(request, messages, cancellationToken),
            AiWorkflowKind.DraftReply => await DraftReplyWorkflowAsync(request, messages, cancellationToken),
            AiWorkflowKind.TriageInbox => TriageInboxWorkflow(messages),
            AiWorkflowKind.CleanNewsletters => CleanNewslettersWorkflow(messages),
            AiWorkflowKind.ExtractTasks => ExtractTasksWorkflow(messages),
            AiWorkflowKind.MeetingPrep => await MeetingPrepWorkflowAsync(messages, cancellationToken),
            AiWorkflowKind.FollowUpReminders => FollowUpWorkflow(messages),
            AiWorkflowKind.DetectVip => DetectVipWorkflow(messages),
            AiWorkflowKind.InboxZeroCoach => InboxZeroWorkflow(messages),
            _ => new AiWorkflowResult(
                request.Kind,
                AiActionDisposition.SuggestOnly,
                "Unsupported workflow",
                "This workflow is not available yet.",
                [],
                [])
            {
                ConfidencePercent = 0,
                Explanation = "No local workflow is registered for this request.",
                SuggestedAction = "Choose an available workflow"
            }
        };
    }

    public async Task<AiSemanticSearchResult> SearchSemanticAsync(
        AiSemanticSearchRequest request,
        AiAnalysisOptions options,
        CancellationToken cancellationToken)
    {
        var query = request.Query.Trim();
        var safeOptions = await ResolveOptionsAsync(options, cancellationToken);
        if (!safeOptions.IsEnabled)
        {
            return new AiSemanticSearchResult(
                query,
                "Enable local Assistant suggestions before running semantic search.",
                SemanticSearchPrivacyNote(),
                []) { IsEnabled = false };
        }

        if (query.Length == 0)
        {
            return new AiSemanticSearchResult(
                query,
                "Enter a semantic search query.",
                SemanticSearchPrivacyNote(),
                []);
        }

        // Vectors are intentionally ephemeral. There is no existing index to
        // reuse when this request declines a fresh local rebuild.
        if (!request.RebuildIndex)
        {
            return new AiSemanticSearchResult(
                query,
                "No reusable semantic index is stored. Allow a fresh local rebuild to search; no vectors are persisted.",
                SemanticSearchPrivacyNote(),
                []);
        }

        if (!safeOptions.UseLocalEmbeddings)
        {
            return new AiSemanticSearchResult(
                query,
                embeddingGenerator is ILocalAiEmbeddingGenerator
                    ? "Enable local embeddings to build an on-device semantic index for this search."
                    : "A trusted local embedding generator is unavailable for semantic search.",
                SemanticSearchPrivacyNote(),
                []);
        }

        var limit = Math.Clamp(request.Limit, 1, 25);
        var messages = await FetchRecentMessagesAsync(Math.Max(safeOptions.Limit, limit * 5), cancellationToken);
        var queryVector = await embeddingGenerator.GenerateAsync(query, cancellationToken);
        var hits = new List<AiSemanticSearchHit>();
        foreach (var message in messages)
        {
            var text = SemanticText(message);
            var vector = await embeddingGenerator.GenerateAsync(text, cancellationToken);
            var score = CosineSimilarity(queryVector, vector);
            if (score <= 0)
            {
                continue;
            }

            hits.Add(new AiSemanticSearchHit(
                message,
                score,
                ExplainSemanticHit(query, message, score)));
        }

        return new AiSemanticSearchResult(
            query,
            $"Local ephemeral semantic index scanned {messages.Count} recent message(s); no vectors persisted.",
            SemanticSearchPrivacyNote(),
            hits
                .OrderByDescending(hit => hit.Score)
                .ThenByDescending(hit => hit.Message.Date)
                .Take(limit)
                .ToArray());
    }

    private async Task<AiWorkflowResult> SummarizeInboxWorkflowAsync(
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken)
    {
        var generated = await textConnector.GenerateAsync(
            new AiTextGenerationRequest("Inbox summary", messages.Take(20).ToArray(), null),
            cancellationToken);
        var sources = messages.Take(20).ToArray();
        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.SummarizeInbox,
                AiActionDisposition.SuggestOnly,
                "Inbox summary",
                generated.Summary,
                generated.KeyPoints,
                sources.Select(message => message.Id).ToArray()),
            "Summary uses the most recent local messages and the active local text connector.",
            72,
            "Review the summary before acting",
            sources);
    }

    private async Task<AiWorkflowResult> PrepareReplyWorkflowAsync(
        AiWorkflowRequest request,
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken)
    {
        var (message, target) = await ReadReplyTargetAsync(request, messages, cancellationToken);
        if (target is null)
        {
            return EmptyWorkflow(AiWorkflowKind.PrepareReply, "No message is available for reply preparation.");
        }

        if (message is null || message.Summary.Id != target.Id ||
            message.Summary.AccountId != target.AccountId || !message.HasUsableProjection)
            return ContentUnavailableWorkflow(AiWorkflowKind.PrepareReply, target);
        target = message.Summary;
        var body = message.PlainTextBody;
        var suggestions = new[]
        {
            $"Acknowledge {target.From} and reference \"{target.Subject}\".",
            FirstSentence(body) is { Length: > 0 } sentence ? $"Answer the main point: {sentence}" : "Ask a clarifying question before committing.",
            "Keep this as a draft suggestion; sending still requires the normal Tapal mail policy."
        };
        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.PrepareReply,
                AiActionDisposition.SuggestOnly,
                $"Reply prep: {target.Subject}",
                "Draft guidance prepared locally. No mail was sent or queued.",
                suggestions,
                [target.Id]),
            "Reply guidance uses the selected message subject, sender, and available local body.",
            78,
            "Create an editable draft after review",
            [target]);
    }

    private async Task<AiWorkflowResult> DraftReplyWorkflowAsync(
        AiWorkflowRequest request,
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken)
    {
        var (message, target) = await ReadReplyTargetAsync(request, messages, cancellationToken);
        if (target is null)
        {
            return EmptyWorkflow(AiWorkflowKind.DraftReply, "No message is available for reply drafting.");
        }

        if (message is null || message.Summary.Id != target.Id ||
            message.Summary.AccountId != target.AccountId || !message.HasUsableProjection)
            return ContentUnavailableWorkflow(AiWorkflowKind.DraftReply, target);
        target = message.Summary;
        var body = message.PlainTextBody;
        var draft = new StringBuilder()
            .AppendLine("Hi,")
            .AppendLine()
            .AppendLine($"Thanks for your note about {CleanSubject(target.Subject)}.")
            .AppendLine(FirstSentence(body) is { Length: > 0 } sentence
                ? $"I saw the main point: {sentence}"
                : "Could you share the details you would like me to address?")
            .AppendLine()
            .AppendLine("I will review this and get back to you with the next step.")
            .Append("Best,")
            .ToString();

        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.DraftReply,
                AiActionDisposition.SuggestOnly,
                $"Reply draft: {target.Subject}",
                "A local draft suggestion was prepared. It was not saved, queued, or sent.",
                [draft, "Edit the draft before using it. Sending still requires the normal Tapal mail policy."],
                [target.Id]),
            "Draft text uses the selected message subject and available local body.",
            73,
            "Review and edit the draft before sending",
            [target]);
    }

    private async Task<(MailMessage? Message, MailMessageSummary? Target)> ReadReplyTargetAsync(
        AiWorkflowRequest request,
        IReadOnlyList<MailMessageSummary> recentMessages,
        CancellationToken cancellationToken)
    {
        // An explicit UI selection or authorized MCP message ID is a direct
        // read target. It need not occur in the unrelated recent-mail page.
        var explicitId = string.IsNullOrWhiteSpace(request.MessageId) ? null : request.MessageId;
        if (LegacySampleMailboxIdentity.IsReservedAccountId(request.ExpectedAccountId))
            return (null, null);

        var target = explicitId is null ? recentMessages.FirstOrDefault() : null;
        if (target is not null && request.ExpectedAccountId is not null &&
            !string.Equals(target.AccountId, request.ExpectedAccountId, StringComparison.Ordinal))
        {
            return (null, null);
        }
        var id = explicitId ?? target?.Id;
        if (id is null)
        {
            return (null, null);
        }

        var message = await queryService.ReadMessageAsync(id, cancellationToken);
        // Historical sample rows lack authenticated fixture provenance. A
        // direct message ID must not bypass the combined-search exclusion.
        if (message is not null &&
            LegacySampleMailboxIdentity.IsReservedAccountId(message.Summary.AccountId))
            return (null, null);

        if (explicitId is not null)
        {
            if (!string.Equals(message?.Summary.Id, explicitId, StringComparison.Ordinal) ||
                (request.ExpectedAccountId is not null &&
                    !string.Equals(message?.Summary.AccountId, request.ExpectedAccountId, StringComparison.Ordinal)) ||
                (request.ExpectedMessageLocalIncarnationToken is not null &&
                    !string.Equals(message?.Summary.LocalIncarnationToken,
                        request.ExpectedMessageLocalIncarnationToken, StringComparison.Ordinal)))
            {
                return (null, null);
            }

            target = message!.Summary;
        }

        return (message, target);
    }

    private AiWorkflowResult TriageInboxWorkflow(IReadOnlyList<MailMessageSummary> messages)
    {
        var priorities = BuildPriorityInbox(messages).Take(15).ToArray();
        var suggestions = priorities.Length == 0
            ? ["No priority messages were detected in the current local window."]
            : priorities
                .Select(item => $"{item.SuggestedAction}: {item.Message.Subject} - {item.Reason}; {item.ConfidencePercent}% confidence")
                .ToArray();

        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.TriageInbox,
                AiActionDisposition.SuggestOnly,
                "Inbox triage",
                priorities.Length == 0
                    ? "No urgent triage candidates were found."
                    : $"{priorities.Length} message(s) ranked for local triage.",
                suggestions,
                priorities.Select(item => item.Message.Id).ToArray()),
            "Triage ranks local unread, flagged, action-language, meeting, newsletter, and recency signals.",
            priorities.Length == 0 ? 30 : 77,
            "Review the ranked list before taking action",
            priorities.Select(item => item.Message));
    }

    private AiWorkflowResult CleanNewslettersWorkflow(IReadOnlyList<MailMessageSummary> messages)
    {
        var suggestions = BuildUnsubscribeSuggestions(messages).Take(15).ToArray();
        var sourceIds = suggestions.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var sources = messages.Where(message => sourceIds.Contains(message.Id)).ToArray();
        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.CleanNewsletters,
                AiActionDisposition.RequiresApproval,
                "Newsletter cleanup",
                suggestions.Length == 0
                    ? "No likely newsletter cleanup candidates were found."
                    : $"{suggestions.Length} likely newsletter cleanup candidate(s) found. Tapal will only suggest; archive/delete still needs user or agent policy approval.",
                suggestions.Select(item => $"{item.Sender}: {item.Subject} - {item.Reason}").ToArray(),
                suggestions.Select(item => item.MessageId).ToArray()),
            "Cleanup candidates are based on local sender, subject, and unsubscribe/newsletter signals.",
            suggestions.Length == 0 ? 30 : 76,
            "Review candidates before archive, delete, or unsubscribe",
            sources);
    }

    private AiWorkflowResult ExtractTasksWorkflow(IReadOnlyList<MailMessageSummary> messages)
    {
        var taskMessages = messages
            .Where(message => LooksActionable(message.Subject) || LooksActionable(message.BodyPreview))
            .Take(20)
            .ToArray();
        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.ExtractTasks,
                AiActionDisposition.SuggestOnly,
                "Task extraction",
                taskMessages.Length == 0 ? "No likely tasks were found." : $"{taskMessages.Length} likely task-bearing message(s) found.",
                taskMessages.Select(message => $"{message.Subject}: {FirstSentence(message.BodyPreview)}").ToArray(),
                taskMessages.Select(message => message.Id).ToArray()),
            "Task extraction looks for local action language in subjects and previews.",
            taskMessages.Length == 0 ? 35 : 74,
            "Turn reviewed items into tasks manually",
            taskMessages);
    }

    private async Task<AiWorkflowResult> MeetingPrepWorkflowAsync(
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken)
    {
        var meetings = BuildMeetingExtractions(messages).Take(10).ToArray();
        var context = TimeZoneInfo.Local;
        var rangeStart = DateTimeOffset.UtcNow;
        var rangeEnd = rangeStart.AddDays(7);
        CalendarOccurrenceQueryResult? result = null;
        if (personalInformationService is not null)
        {
            try
            {
                result = await CalendarOccurrenceQueryService.QueryAsync(personalInformationService,
                    new CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope.AllAccounts, [], IncludeLocal: true),
                    new CalendarOccurrenceQuery(rangeStart, rangeEnd, context),
                    CalendarSourceReadLimits.Default, CalendarOccurrenceLimits.Default, cancellationToken);
            }
            catch (NotSupportedException)
            {
                // Older hosts cannot prove source closure. Do not substitute a stored-row page.
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var upcoming = result?.IsComplete == true
            ? result.Expansion!.Occurrences.Take(10).ToArray()
            : Array.Empty<CalendarOccurrence>();
        var calendarStatus = result is null ? AiCalendarContextStatus.Unavailable
            : result.IsComplete ? AiCalendarContextStatus.Complete : AiCalendarContextStatus.NeedsReview;
        var calendarNote = calendarStatus switch
        {
            AiCalendarContextStatus.Unavailable => "Calendar context is unavailable; meeting prep includes mail signals only.",
            AiCalendarContextStatus.NeedsReview => "Calendar context needs review; no partial calendar suggestions are shown.",
            _ => $"Showing {upcoming.Length} of {result!.Expansion!.Total} calendar occurrence(s) in the next seven days."
        };
        var suggestions = meetings.Select(item => $"{item.Subject}: {item.Reason}").Concat(
            upcoming.Select(item => $"Upcoming: {item.SourceEvent.Summary} · {CalendarMeetingTime(item, context)}")).ToArray();
        var calendar = new AiCalendarContext(calendarStatus, rangeStart, rangeEnd, context.Id,
            result?.IsComplete == true ? result.Expansion!.Total : null,
            upcoming.Select(item => new AiCalendarOccurrenceSource(item.OccurrenceKey, item.MasterEventId,
                item.SourceEventId, item.SourceAccountId, item.Timing.StartsAt, item.Timing.EndsAt)).ToArray())
        {
            SourceStatus = result?.SourceStatus.ToString(),
            SourceFailure = result?.SourceFailure?.ToString(),
            ExpansionStatus = result?.Expansion?.Status.ToString(),
            ObservationCodes = result?.Expansion?.Observations.Select(item => item.Code.ToString()).Distinct().ToArray() ?? [],
            ObservationCount = result?.Expansion?.ObservationCount ?? 0
        };
        var sourceIds = meetings.Select(item => item.SourceMessageId).ToHashSet(StringComparer.Ordinal);
        var sources = messages.Where(message => sourceIds.Contains(message.Id)).ToArray();
        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.MeetingPrep,
                AiActionDisposition.SuggestOnly,
                "Meeting prep",
                $"{suggestions.Length} meeting prep signal(s) shown. {calendarNote}",
                suggestions,
                meetings.Select(item => item.SourceMessageId).ToArray()) { CalendarContext = calendar },
            $"Meeting prep combines local meeting-like mail signals with complete upcoming calendar occurrences. {calendarNote}",
            suggestions.Length == 0 ? 35 : 73,
            "Review context before the meeting",
            sources);
    }

    private static string CalendarMeetingTime(CalendarOccurrence item, TimeZoneInfo context)
    {
        if (item.Timing.Start.Kind == CalendarTemporalKind.Date)
            return $"All day, starting {item.Timing.Start.Value:MMM d, yyyy}";
        return $"{TimeZoneInfo.ConvertTime(item.Timing.StartsAt, context):MMM d, yyyy HH:mm} ({context.Id})";
    }

    private AiWorkflowResult FollowUpWorkflow(IReadOnlyList<MailMessageSummary> messages)
    {
        var followUps = BuildFollowUps(messages).Take(15).ToArray();
        var sourceIds = followUps.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var sources = messages.Where(message => sourceIds.Contains(message.Id)).ToArray();
        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.FollowUpReminders,
                AiActionDisposition.SuggestOnly,
                "Follow-up reminders",
                followUps.Length == 0 ? "No follow-up reminders were found." : $"{followUps.Length} follow-up candidate(s) found.",
                followUps.Select(item => $"{item.Contact}: {item.Subject} - {item.Reason}").ToArray(),
                followUps.Select(item => item.MessageId).ToArray()),
            "Follow-up reminders use local unread, flagged, question, and action-language signals.",
            followUps.Length == 0 ? 35 : 75,
            "Review and create reminders manually",
            sources);
    }

    private AiWorkflowResult DetectVipWorkflow(IReadOnlyList<MailMessageSummary> messages)
    {
        var candidates = messages
            .Where(message => !LooksNewsletter(message.From, message.Subject, message.BodyPreview))
            .GroupBy(message => message.From, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var sourceMessages = group
                    .OrderByDescending(message => message.Date)
                    .Take(4)
                    .ToArray();
                var score =
                    sourceMessages.Count(message => !message.IsRead) * 2 +
                    sourceMessages.Count(message => message.IsFlagged) * 3 +
                    sourceMessages.Count(message => LooksActionable(message.Subject) || LooksActionable(message.BodyPreview)) * 3 +
                    sourceMessages.Count(message => LooksMeeting(message.Subject, message.BodyPreview)) * 2;
                return new
                {
                    Sender = group.Key,
                    Score = score,
                    Messages = sourceMessages
                };
            })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Sender, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToArray();

        var suggestions = candidates.Length == 0
            ? ["No VIP candidates were detected in the current local window."]
            : candidates
                .Select(candidate =>
                    $"{candidate.Sender}: {candidate.Score} VIP signal(s) across {candidate.Messages.Length} recent message(s). Consider VIP, safe-sender, or priority treatment after review.")
                .ToArray();

        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.DetectVip,
                AiActionDisposition.SuggestOnly,
                "VIP detection",
                candidates.Length == 0
                    ? "No VIP candidates were found."
                    : $"{candidates.Length} possible VIP sender(s) found.",
                suggestions,
                candidates.SelectMany(candidate => candidate.Messages.Select(message => message.Id)).Distinct(StringComparer.Ordinal).ToArray()),
            "VIP detection uses local sender frequency plus unread, flagged, action, and meeting signals.",
            candidates.Length == 0 ? 30 : 70,
            "Review senders before marking anyone as VIP",
            candidates.SelectMany(candidate => candidate.Messages).DistinctBy(message => message.Id));
    }

    private AiWorkflowResult InboxZeroWorkflow(IReadOnlyList<MailMessageSummary> messages)
    {
        var priorities = BuildPriorityInbox(messages).Take(10).ToArray();
        var newsletters = BuildUnsubscribeSuggestions(messages).Take(10).ToArray();
        var tasks = messages
            .Where(message => LooksActionable(message.Subject) || LooksActionable(message.BodyPreview))
            .Take(10)
            .ToArray();
        var meetings = BuildMeetingExtractions(messages).Take(10).ToArray();
        var suggestions = new List<string>();
        if (priorities.Length > 0)
        {
            suggestions.Add($"Start with {priorities.Length} priority message(s), highest first.");
        }

        if (tasks.Length > 0)
        {
            suggestions.Add($"Turn {tasks.Length} action-oriented message(s) into replies or tasks.");
        }

        if (newsletters.Length > 0)
        {
            suggestions.Add($"Batch-review {newsletters.Length} newsletter or unsubscribe candidate(s).");
        }

        if (meetings.Length > 0)
        {
            suggestions.Add($"Prepare or file {meetings.Length} meeting-related message(s).");
        }

        if (messages.Count(message => !message.IsRead) > 0)
        {
            suggestions.Add($"Clear {messages.Count(message => !message.IsRead)} unread message(s) by priority, not by date.");
        }

        if (suggestions.Count == 0)
        {
            suggestions.Add("The current local window is already calm. Keep new messages triaged by action, waiting, and archive.");
        }

        var sourceIds = priorities.Select(item => item.Message.Id)
            .Concat(newsletters.Select(item => item.MessageId))
            .Concat(tasks.Select(message => message.Id))
            .Concat(meetings.Select(item => item.SourceMessageId))
            .ToHashSet(StringComparer.Ordinal);
        var sources = messages.Where(message => sourceIds.Contains(message.Id)).Take(20).ToArray();

        return ExplainWorkflow(
            new AiWorkflowResult(
                AiWorkflowKind.InboxZeroCoach,
                AiActionDisposition.SuggestOnly,
                "Inbox zero coaching",
                "Local coaching plan prepared. No mail was moved, archived, deleted, or marked.",
                suggestions,
                sources.Select(message => message.Id).ToArray()),
            "Inbox-zero coaching combines local priority, task, newsletter, meeting, unread, and recency signals.",
            messages.Count == 0 ? 30 : 74,
            "Review the plan and act manually",
            sources);
    }

    private async Task<AiThreadSummary?> SummarizeThreadFromMessagesAsync(
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0)
        {
            return null;
        }

        var generated = await textConnector.GenerateAsync(
            new AiTextGenerationRequest("Thread summary", messages, null),
            cancellationToken);
        var first = messages.OrderBy(message => message.Date).First();
        return new AiThreadSummary(
            first.ThreadId ?? first.Id,
            first.Subject,
            generated.Summary,
            generated.KeyPoints,
            messages.Select(message => message.Id).ToArray());
    }

    private async Task<IReadOnlyList<MailMessageSummary>> FetchRecentMessagesAsync(
        int limit,
        CancellationToken cancellationToken,
        WellKnownFolder? folderKind = null)
    {
        var boundedLimit = Math.Clamp(limit, 1, MaxAnalysisMessages);
        var page = await queryService.SearchAsync(
            new MailSearchQuery(
                Query: string.Empty,
                AccountIds: [],
                FolderId: null,
                LabelId: null,
                After: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-60)),
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false)
            {
                FolderKind = folderKind
            },
            new PageRequest(0, boundedLimit),
            cancellationToken);
        // The production combined query also excludes this reserved account.
        // Keep injected/alternate query implementations from passing legacy
        // sample summaries to a connector or local embedding generator.
        return page.Items
            .Where(message => !LegacySampleMailboxIdentity.IsReservedAccountId(message.AccountId))
            .ToArray();
    }

    private AiAccountDigest BuildDigest(IReadOnlyList<MailMessageSummary> messages)
    {
        var triage = categorizationService.Triage(messages);
        var newsletterCount = messages.Count(message => LooksNewsletter(message.From, message.Subject, message.BodyPreview));
        var meetingCount = messages.Count(message => LooksMeeting(message.Subject, message.BodyPreview));
        var needsReply = triage.Messages.Count(message =>
            message.Priority is TriagePriority.Urgent or TriagePriority.Actionable ||
            LooksActionable(message.Summary.BodyPreview));
        var summary = $"{messages.Count} recent message(s), {messages.Count(message => !message.IsRead)} unread, {needsReply} likely needing attention.";
        return new AiAccountDigest(
            messages.Count,
            messages.Count(message => !message.IsRead),
            messages.Count(message => message.IsFlagged),
            needsReply,
            newsletterCount,
            meetingCount,
            summary);
    }

    private static IEnumerable<AiPriorityInboxItem> BuildPriorityInbox(IReadOnlyList<MailMessageSummary> messages) =>
        messages
            .Select(message =>
            {
                var score = 0;
                var reasons = new List<string>();
                if (!message.IsRead)
                {
                    score += 30;
                    reasons.Add("unread");
                }

                if (message.IsFlagged)
                {
                    score += 40;
                    reasons.Add("flagged");
                }

                if (LooksActionable(message.Subject) || LooksActionable(message.BodyPreview))
                {
                    score += 25;
                    reasons.Add("action language");
                }

                if (LooksMeeting(message.Subject, message.BodyPreview))
                {
                    score += 15;
                    reasons.Add("meeting context");
                }

                if (LooksNewsletter(message.From, message.Subject, message.BodyPreview))
                {
                    score -= 25;
                    reasons.Add("newsletter-like");
                }

                if (message.HasKnownDate)
                {
                    var ageHours = Math.Max(0, (DateTimeOffset.UtcNow - message.Date).TotalHours);
                    score += Math.Max(0, 20 - (int)Math.Min(20, ageHours / 4));
                }
                var reasonText = string.Join(", ", reasons.DefaultIfEmpty(message.HasKnownDate ? "recent" : "date unknown"));
                return new AiPriorityInboxItem(message, score, reasonText)
                {
                    ConfidencePercent = ConfidenceFromScore(score),
                    SuggestedAction = SuggestedPriorityAction(message, reasons),
                    SourceMessages = [ToSourceMessage(message)]
                };
            })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Message.Date);

    private static IEnumerable<AiFollowUpSuggestion> BuildFollowUps(IReadOnlyList<MailMessageSummary> messages) =>
        messages
            .Where(message => !LooksNewsletter(message.From, message.Subject, message.BodyPreview))
            .Where(message => LooksActionable(message.Subject) || LooksActionable(message.BodyPreview) || message.BodyPreview.Contains("?", StringComparison.Ordinal))
            .OrderByDescending(message => message.IsFlagged)
            .ThenByDescending(message => !message.IsRead)
            .ThenByDescending(message => message.Date)
            .Select(message => new AiFollowUpSuggestion(
                message.Id,
                message.Subject,
                message.From,
                DateTimeOffset.UtcNow.AddDays(1),
                message.IsFlagged ? "Flagged message with likely action needed." : "Likely action or question detected."));

    private static IEnumerable<AiUnsubscribeSuggestion> BuildUnsubscribeSuggestions(IReadOnlyList<MailMessageSummary> messages) =>
        messages
            .Where(message => LooksNewsletter(message.From, message.Subject, message.BodyPreview))
            .OrderByDescending(message => message.Date)
            .Select(message => new AiUnsubscribeSuggestion(
                message.Id,
                message.Subject,
                message.From,
                message.From.Contains("newsletter", StringComparison.OrdinalIgnoreCase)
                    ? "Sender looks like a newsletter source."
                    : "Body or subject includes newsletter/unsubscribe signals."));

    private static IEnumerable<AiMeetingExtraction> BuildMeetingExtractions(IReadOnlyList<MailMessageSummary> messages) =>
        messages
            .Where(message => message.HasKnownDate)
            .Where(message => LooksMeeting(message.Subject, message.BodyPreview))
            .OrderByDescending(message => message.Date)
            .Select(message => new AiMeetingExtraction(
                message.Id,
                message.Subject,
                message.Date.AddDays(1),
                message.To.Concat(message.Cc).Append(message.From).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                "Meeting-like language detected locally."));

    private async Task<AiEmbeddingIndexSummary> BuildEmbeddingIndexAsync(
        IReadOnlyList<MailMessageSummary> messages,
        AiAnalysisOptions options,
        CancellationToken cancellationToken)
    {
        if (!options.UseLocalEmbeddings)
        {
            return new AiEmbeddingIndexSummary(false, 0, embeddingGenerator.Dimensions,
                embeddingGenerator is ILocalAiEmbeddingGenerator
                    ? "Embeddings are opt-in and currently disabled."
                    : "A trusted local embedding generator is unavailable.");
        }

        foreach (var message in messages)
        {
            _ = await embeddingGenerator.GenerateAsync($"{message.Subject}\n{message.From}\n{message.BodyPreview}", cancellationToken);
        }

        return new AiEmbeddingIndexSummary(
            true,
            messages.Count,
            embeddingGenerator.Dimensions,
            "Local ephemeral embedding index generated for this analysis run.");
    }

    private static string SemanticText(MailMessageSummary message) =>
        $"{message.Subject}\n{message.From}\n{string.Join(" ", message.To)}\n{string.Join(" ", message.Cc)}\n{message.BodyPreview}";

    private static double CosineSimilarity(
        IReadOnlyList<float> left,
        IReadOnlyList<float> right)
    {
        var count = Math.Min(left.Count, right.Count);
        var dot = 0d;
        for (var index = 0; index < count; index++)
        {
            dot += left[index] * right[index];
        }

        return dot;
    }

    private static string ExplainSemanticHit(
        string query,
        MailMessageSummary message,
        double score)
    {
        var haystack = SemanticText(message);
        var sharedTerms = SearchTokens(query)
            .Where(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToArray();
        return sharedTerms.Length == 0
            ? $"Local vector similarity {score:0.00} across subject, sender, recipients, and preview."
            : $"Shared local term(s): {string.Join(", ", sharedTerms)}; vector similarity {score:0.00}.";
    }

    private static IEnumerable<string> SearchTokens(string value) =>
        value.Split([' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '/', '\\', '-', '_', '(', ')', '[', ']'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length > 2);

    private static string SemanticSearchPrivacyNote() =>
        "Semantic search runs on this device using local embeddings for the active search only. No mail content or vectors leave Tapal, and no semantic vectors are persisted.";

    private async Task<AiAnalysisOptions> ResolveOptionsAsync(
        AiAnalysisOptions requested, CancellationToken cancellationToken)
    {
        var permitted = analysisPolicy is null
            ? requested
            : await analysisPolicy.ApplyAsync(requested, cancellationToken);
        var effective = NormalizeOptions(requested with
        {
            IsEnabled = requested.IsEnabled && permitted.IsEnabled,
            UseLocalEmbeddings = requested.UseLocalEmbeddings && permitted.UseLocalEmbeddings &&
                embeddingGenerator is ILocalAiEmbeddingGenerator,
            AllowCloudConnectors = requested.AllowCloudConnectors && permitted.AllowCloudConnectors
        });
        return effective;
    }

    private bool CanUseTextConnector(AiAnalysisOptions options, AiConnectorDescriptor connector)
    {
        if (!connector.IsEnabled) return false;
        var requiresCloudAdmission = textConnector is ICloudLanguageModelConnector ||
            connector.Kind == AiConnectorKind.CloudLlm || connector.SendsMailContentOffDevice;
        return !requiresCloudAdmission ||
            (options.AllowCloudConnectors &&
             textConnector is not ICloudLanguageModelConnector { RequiresExplicitContentConsent: true });
    }

    private static AiAnalysisOptions NormalizeOptions(AiAnalysisOptions options) =>
        options.IsEnabled
            ? options with { Limit = Math.Clamp(options.Limit, 1, MaxAnalysisMessages) }
            : AiAnalysisOptions.LocalOnly with { IsEnabled = false };

    private static AiWorkflowResult EmptyWorkflow(AiWorkflowKind kind, string message) =>
        new(kind, AiActionDisposition.SuggestOnly, kind.ToString(), message, [], [])
        {
            ConfidencePercent = 0,
            Explanation = "No source messages were available for this local workflow.",
            SuggestedAction = "Try again after mail is synced"
        };

    private static AiWorkflowResult ContentUnavailableWorkflow(AiWorkflowKind kind, MailMessageSummary source) =>
        new(kind, AiActionDisposition.SuggestOnly, "Message content unavailable",
            "Reply assistance is held because the complete local message content is unavailable. No draft was generated.",
            [], [source.Id])
        {
            ConfidencePercent = 0,
            Explanation = "A message summary is not enough to claim that its body was reviewed.",
            SuggestedAction = "Recover the message content before requesting reply assistance"
        };

    private static AiWorkflowResult ExplainWorkflow(
        AiWorkflowResult result,
        string explanation,
        int confidencePercent,
        string suggestedAction,
        IEnumerable<MailMessageSummary> sourceMessages) =>
        result with
        {
            ConfidencePercent = Math.Clamp(confidencePercent, 0, 100),
            Explanation = explanation,
            SuggestedAction = suggestedAction,
            SourceMessages = sourceMessages.Take(20).Select(ToSourceMessage).ToArray()
        };

    private static AiSourceMessage ToSourceMessage(MailMessageSummary message) =>
        new(
            message.Id,
            string.IsNullOrWhiteSpace(message.Subject) ? "(No subject)" : message.Subject,
            message.From,
            FirstSentence(message.BodyPreview));

    private static int ConfidenceFromScore(int score) =>
        Math.Clamp(50 + score / 2, 50, 95);

    private static string SuggestedPriorityAction(
        MailMessageSummary message,
        IReadOnlyList<string> reasons)
    {
        if (LooksNewsletter(message.From, message.Subject, message.BodyPreview))
        {
            return "Review later or clean up";
        }

        if (LooksMeeting(message.Subject, message.BodyPreview))
        {
            return "Open meeting prep";
        }

        if (LooksActionable(message.Subject) || LooksActionable(message.BodyPreview))
        {
            return "Reply or create a task";
        }

        if (reasons.Contains("flagged", StringComparer.OrdinalIgnoreCase))
        {
            return "Review flagged message";
        }

        return "Review message";
    }

    private static string CleanSubject(string value)
    {
        var subject = value.Trim();
        while (subject.StartsWith("re:", StringComparison.OrdinalIgnoreCase) ||
               subject.StartsWith("fwd:", StringComparison.OrdinalIgnoreCase))
        {
            subject = subject[subject.IndexOf(':')..].TrimStart(':', ' ');
        }

        return subject.Length == 0 ? "your message" : subject;
    }

    private static bool LooksNewsletter(string from, string subject, string preview) =>
        ContainsAny($"{from} {subject} {preview}", "newsletter", "unsubscribe", "digest", "roundup", "no-reply", "noreply", "marketing");

    private static bool LooksMeeting(string subject, string preview) =>
        ContainsAny($"{subject} {preview}", "meeting", "calendar", "invite", "sync", "standup", "review", "call", "rsvp", "agenda");

    private static bool LooksActionable(string value) =>
        ContainsAny(value, "please", "action", "todo", "follow up", "follow-up", "approve", "review", "reply", "urgent", "asap", "before friday", "by friday");

    private static bool ContainsAny(string value, params string[] needles) =>
        needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private static string FirstSentence(string value)
    {
        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var end = normalized.IndexOfAny(['.', '!', '?']);
        return end > 0 ? normalized[..Math.Min(end + 1, 180)] : normalized[..Math.Min(normalized.Length, 180)];
    }
}
