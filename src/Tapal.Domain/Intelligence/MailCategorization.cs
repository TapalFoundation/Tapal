using System.Text.RegularExpressions;
using Tapal.Core.Domain;

namespace Tapal.Core.Intelligence;

public enum MailRuleMatchKind
{
    SubjectContains,
    SubjectStarts,
    SubjectRegex,
    SenderContains,
    SenderEndsWith,
    ToContains,
    EmptySubject
}

public enum TriagePriority
{
    Urgent = 1,
    Actionable = 2,
    Informational = 3,
    LowPriority = 4,
    Uncategorized = 5
}

public enum DailyBriefLane
{
    Now = 1,
    Action = 2,
    Read = 3,
    Later = 4,
    Review = 5
}

public sealed record MailCategorizationRule(
    string Category,
    string Label,
    MailRuleMatchKind MatchKind,
    string Pattern,
    bool SafeToDelete,
    int Priority);

public sealed record CategorizedMailMessage(
    string Id,
    string Subject,
    string From,
    IReadOnlyList<string> To,
    DateTimeOffset Date,
    bool IsRead,
    bool IsFlagged)
{
    public bool HasKnownDate { get; init; } = true;
}

public sealed record MailCategoryBucket(
    string Category,
    string Label,
    int Count,
    bool SafeToDelete,
    IReadOnlyList<CategorizedMailMessage> Samples,
    IReadOnlyList<string> MessageIds);

public sealed record MailCategorizationResult(
    int TotalScanned,
    IReadOnlyList<MailCategoryBucket> Categories);

public sealed record TriagedMailMessage(
    MailMessageSummary Summary,
    TriagePriority Priority,
    string Label,
    DailyBriefLane Lane,
    string Rationale);

public sealed record DailyBriefClassification(
    MailMessageSummary Summary,
    DailyBriefLane Lane,
    string LaneLabel,
    string Rationale,
    bool IsUserCorrection);

public sealed record MailTriageResult(
    int TotalUnread,
    IReadOnlyList<TriagedMailMessage> Messages);

public sealed record BulkCleanupPreview(
    string Category,
    bool SafeToDelete,
    int Count,
    IReadOnlyList<string> MessageIds,
    IReadOnlyList<CategorizedMailMessage> Samples,
    string Warning);

public sealed class MailCategorizationService
{
    public static IReadOnlyList<MailCategorizationRule> DefaultCategorizationRules { get; } =
    [
        new("meeting-notification", "Calendar/Meeting Notifications", MailRuleMatchKind.SubjectStarts, "Notification:", true, 10),
        new("calendar-response", "Calendar Invite Responses", MailRuleMatchKind.SubjectRegex, "^(Accepted|Declined|Tentative):", true, 11),
        new("empty-subject", "Empty Subject Lines", MailRuleMatchKind.EmptySubject, string.Empty, true, 12),
        new("test-message", "Test Messages", MailRuleMatchKind.SubjectRegex, "^test$|^test message", true, 13),
        new("unsubscribe", "Unsubscribe/Auto-generated Tokens", MailRuleMatchKind.SubjectRegex, "unsub|ListUnsub|^[A-Za-z0-9+/=]{20,}$", true, 14),
        new("academic", "Academic", MailRuleMatchKind.SubjectRegex, "paper|manuscript|journal|IEEE|ACM|Springer|Elsevier|conference|workshop|symposium|colloquium|PRISM|thesis|dissertation", false, 20),
        new("newsletter-cfp", "Newsletters & Call for Papers", MailRuleMatchKind.SubjectRegex, "CFP|call for|newsletter|digest|weekly|monthly", false, 25),
        new("reply-forward", "Replies & Forwards", MailRuleMatchKind.SubjectRegex, "^(Re|Fwd|Fw):", false, 90)
    ];

    public static IReadOnlyList<MailCategorizationRule> DefaultTriageRules { get; } =
    [
        new("urgent", "Urgent", MailRuleMatchKind.SubjectContains, "urgent", false, 1),
        new("urgent", "Urgent", MailRuleMatchKind.SubjectContains, "asap", false, 1),
        new("important", "Important", MailRuleMatchKind.SubjectContains, "important", false, 1),
        new("invoice", "Invoice", MailRuleMatchKind.SubjectContains, "invoice", false, 2),
        new("payment", "Payment", MailRuleMatchKind.SubjectContains, "payment", false, 2),
        new("deadline", "Deadline", MailRuleMatchKind.SubjectContains, "deadline", false, 2),
        new("action-required", "Action Required", MailRuleMatchKind.SubjectContains, "action required", false, 2),
        new("expiration", "Expiration", MailRuleMatchKind.SubjectContains, "expir", false, 2),
        new("renewal", "Renewal", MailRuleMatchKind.SubjectContains, "renew", false, 2),
        new("github", "GitHub", MailRuleMatchKind.SenderEndsWith, "@github.com", false, 3),
        new("linkedin", "LinkedIn", MailRuleMatchKind.SenderEndsWith, "@linkedin.com", false, 3),
        new("automated", "Automated", MailRuleMatchKind.SenderContains, "noreply", false, 3),
        new("automated", "Automated", MailRuleMatchKind.SenderContains, "no-reply", false, 3),
        new("notification", "Notification", MailRuleMatchKind.SenderContains, "notification", false, 3),
        new("newsletter", "Newsletter", MailRuleMatchKind.SenderContains, "newsletter", false, 4),
        new("marketing", "Marketing", MailRuleMatchKind.SenderContains, "marketing", false, 4),
        new("promotion", "Promotion", MailRuleMatchKind.SenderContains, "promo", false, 4),
        new("digest", "Digest", MailRuleMatchKind.SenderContains, "digest", false, 4),
        new("substack", "Substack", MailRuleMatchKind.SenderEndsWith, "@substack.com", false, 4)
    ];

    private readonly Dictionary<string, Regex?> regexCache = new(StringComparer.Ordinal);

    public MailCategorizationResult Categorize(
        IEnumerable<MailMessageSummary> messages,
        IEnumerable<MailCategorizationRule>? customRules = null,
        int? limit = null)
    {
        var orderedRules = MergeRules(DefaultCategorizationRules, customRules).ToArray();
        var buckets = new Dictionary<string, MutableBucket>(StringComparer.Ordinal);
        var scanned = 0;

        foreach (var message in messages.Take(limit ?? int.MaxValue))
        {
            scanned++;
            var rule = orderedRules.FirstOrDefault(candidate => Matches(message, candidate));
            if (rule is null)
            {
                continue;
            }

            if (!buckets.TryGetValue(rule.Category, out var bucket))
            {
                bucket = new MutableBucket(rule.Category, rule.Label, rule.SafeToDelete);
                buckets[rule.Category] = bucket;
            }

            bucket.MessageIds.Add(message.Id);
            if (bucket.Samples.Count < 5)
            {
                bucket.Samples.Add(ToCategorizedMessage(message));
            }
        }

        return new MailCategorizationResult(
            scanned,
            buckets.Values
                .OrderByDescending(bucket => bucket.Count)
                .ThenBy(bucket => bucket.Category, StringComparer.Ordinal)
                .Select(bucket => new MailCategoryBucket(
                    bucket.Category,
                    bucket.Label,
                    bucket.Count,
                    bucket.SafeToDelete,
                    bucket.Samples.ToArray(),
                    bucket.MessageIds.ToArray()))
                .ToArray());
    }

    public MailTriageResult Triage(
        IEnumerable<MailMessageSummary> messages,
        IEnumerable<MailCategorizationRule>? customRules = null,
        int? limit = null)
    {
        var triaged = messages
            .Where(message => !message.IsRead)
            .Take(limit ?? int.MaxValue)
            .Select(message =>
            {
                var classification = ClassifyForDailyBrief(message, customRules: customRules);
                return new TriagedMailMessage(
                    message,
                    PriorityFromLane(classification.Lane),
                    classification.LaneLabel,
                    classification.Lane,
                    classification.Rationale);
            })
            .OrderBy(message => message.Priority)
            .ThenByDescending(message => message.Summary.Date)
            .ToArray();

        return new MailTriageResult(triaged.Length, triaged);
    }

    public DailyBriefClassification ClassifyForDailyBrief(
        MailMessageSummary message,
        DailyBriefLane? userCorrection = null,
        IEnumerable<MailCategorizationRule>? customRules = null)
    {
        if (userCorrection is { } correctedLane)
        {
            return new DailyBriefClassification(
                message,
                correctedLane,
                DailyBriefLaneLabel(correctedLane),
                $"Your local sender correction places this mail in {DailyBriefLaneLabel(correctedLane)}. Provider categories are unchanged.",
                IsUserCorrection: true);
        }

        if (message.IsFlagged)
        {
            return new DailyBriefClassification(
                message,
                DailyBriefLane.Now,
                DailyBriefLaneLabel(DailyBriefLane.Now),
                "This message is flagged, so Tapal keeps it at the front of the local brief.",
                IsUserCorrection: false);
        }

        var rule = MergeRules(DefaultTriageRules, customRules)
            .FirstOrDefault(candidate => Matches(message, candidate));
        if (rule is null)
        {
            return new DailyBriefClassification(
                message,
                DailyBriefLane.Review,
                DailyBriefLaneLabel(DailyBriefLane.Review),
                "No strong local priority signal matched, so Tapal leaves this message visible for review.",
                IsUserCorrection: false);
        }

        var lane = LaneFromRule(rule.Priority);
        var rationale = lane switch
        {
            DailyBriefLane.Now => $"The subject contains a time-sensitive signal classified as {rule.Label}.",
            DailyBriefLane.Action => $"The subject contains an action signal classified as {rule.Label}.",
            DailyBriefLane.Read => $"The sender looks automated or informational and matched {rule.Label}.",
            DailyBriefLane.Later => $"The sender looks like recurring bulk mail and matched {rule.Label}.",
            _ => "No strong local priority signal matched, so Tapal leaves this message visible for review."
        };
        return new DailyBriefClassification(
            message,
            lane,
            DailyBriefLaneLabel(lane),
            rationale,
            IsUserCorrection: false);
    }

    public static string DailyBriefLaneLabel(DailyBriefLane lane) =>
        lane switch
        {
            DailyBriefLane.Now => "Now",
            DailyBriefLane.Action => "Action",
            DailyBriefLane.Read => "Read",
            DailyBriefLane.Later => "Later",
            _ => "Review"
        };

    public BulkCleanupPreview PreviewCleanup(
        MailCategorizationResult categorization,
        string category)
    {
        var bucket = categorization.Categories.FirstOrDefault(item =>
            string.Equals(item.Category, category, StringComparison.OrdinalIgnoreCase));
        if (bucket is null)
        {
            return new BulkCleanupPreview(
                category,
                SafeToDelete: false,
                Count: 0,
                MessageIds: [],
                Samples: [],
                Warning: "Category was not found in the latest categorization result.");
        }

        return new BulkCleanupPreview(
            bucket.Category,
            bucket.SafeToDelete,
            bucket.Count,
            bucket.MessageIds,
            bucket.Samples,
            bucket.SafeToDelete
                ? "Preview only. Tapal will still require explicit approval before moving messages."
                : "This category is not marked safe-to-delete. Review every sample before approving.");
    }

    private static IEnumerable<MailCategorizationRule> MergeRules(
        IReadOnlyList<MailCategorizationRule> defaults,
        IEnumerable<MailCategorizationRule>? customRules) =>
        (customRules ?? []).Concat(defaults).OrderBy(rule => rule.Priority);

    private bool Matches(MailMessageSummary message, MailCategorizationRule rule)
    {
        var subject = message.Subject ?? string.Empty;
        var subjectLower = subject.ToLowerInvariant();
        var senderLower = ExtractAddress(message.From).ToLowerInvariant();
        var patternLower = rule.Pattern.ToLowerInvariant();

        return rule.MatchKind switch
        {
            MailRuleMatchKind.EmptySubject => string.IsNullOrWhiteSpace(subject),
            MailRuleMatchKind.SubjectContains => subjectLower.Contains(patternLower, StringComparison.Ordinal),
            MailRuleMatchKind.SubjectStarts => subjectLower.StartsWith(patternLower, StringComparison.Ordinal),
            MailRuleMatchKind.SubjectRegex => RegexFor(rule.Pattern)?.IsMatch(subject) == true,
            MailRuleMatchKind.SenderContains => senderLower.Contains(patternLower, StringComparison.Ordinal),
            MailRuleMatchKind.SenderEndsWith => senderLower.EndsWith(patternLower, StringComparison.Ordinal),
            MailRuleMatchKind.ToContains => message.To.Any(to => to.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private Regex? RegexFor(string pattern)
    {
        if (regexCache.TryGetValue(pattern, out var regex))
        {
            return regex;
        }

        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException)
        {
            regex = null;
        }

        regexCache[pattern] = regex;
        return regex;
    }

    private static DailyBriefLane LaneFromRule(int priority) =>
        priority switch
        {
            <= 1 => DailyBriefLane.Now,
            2 => DailyBriefLane.Action,
            3 => DailyBriefLane.Read,
            4 => DailyBriefLane.Later,
            _ => DailyBriefLane.Review
        };

    private static TriagePriority PriorityFromLane(DailyBriefLane lane) =>
        lane switch
        {
            DailyBriefLane.Now => TriagePriority.Urgent,
            DailyBriefLane.Action => TriagePriority.Actionable,
            DailyBriefLane.Read => TriagePriority.Informational,
            DailyBriefLane.Later => TriagePriority.LowPriority,
            _ => TriagePriority.Uncategorized
        };

    private static CategorizedMailMessage ToCategorizedMessage(MailMessageSummary message) =>
        new(
            message.Id,
            message.Subject,
            message.From,
            message.To,
            message.Date,
            message.IsRead,
            message.IsFlagged) { HasKnownDate = message.HasKnownDate };

    private static string ExtractAddress(string value)
    {
        var start = value.IndexOf('<', StringComparison.Ordinal);
        var end = value.IndexOf('>', StringComparison.Ordinal);
        return start >= 0 && end > start ? value[(start + 1)..end] : value;
    }

    private sealed class MutableBucket
    {
        public MutableBucket(string category, string label, bool safeToDelete)
        {
            Category = category;
            Label = label;
            SafeToDelete = safeToDelete;
        }

        public string Category { get; }

        public string Label { get; }

        public bool SafeToDelete { get; }

        public List<CategorizedMailMessage> Samples { get; } = [];

        public List<string> MessageIds { get; } = [];

        public int Count => MessageIds.Count;
    }
}
