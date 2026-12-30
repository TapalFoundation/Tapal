using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Mime;

namespace Tapal.App.Services;

public enum CleaningGroupKind
{
    MailingList,
    Sender,
    Domain,
    Campaign,
    Category,
    Folder,
    OldUnread,
    Attachment,
    Review
}

public enum CleaningRiskLevel
{
    Low,
    Medium,
    High
}

public sealed record CleaningAssistantScanRequest(
    int MaxMessages = 1_000_000,
    int PageSize = 1_000,
    int MaxRawHeaderReads = 10_000,
    int MaxGroups = 40);

public sealed record CleaningAssistantScanProgress(
    int TotalAvailable,
    int TotalScanned,
    int RawHeadersInspected);

public sealed record CleaningAssistantScanResult(
    int TotalAvailable,
    int TotalScanned,
    int RawHeadersInspected,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<CleaningGroupCandidate> Groups);

public sealed record CleaningGroupCandidate(
    string Id,
    CleaningGroupKind Kind,
    string Title,
    string Detail,
    string EvidenceSummary,
    int Count,
    int EligibleCount,
    int ProtectedCount,
    int UnreadCount,
    int AccountCount,
    int FolderCount,
    IReadOnlyList<string> AccountIds,
    DateTimeOffset OldestMessageAt,
    DateTimeOffset NewestMessageAt,
    CleaningRiskLevel Risk,
    int ConfidencePercent,
    string RecommendedAction,
    string UnsubscribeStatus,
    IReadOnlyList<string> Signals,
    IReadOnlyList<string> MessageIds,
    IReadOnlyList<string> EligibleMessageIds,
    IReadOnlyList<string> ProtectedMessageIds,
    IReadOnlyList<CleaningUnsubscribeOption> UnsubscribeOptions,
    IReadOnlyList<CleaningMessageSample> Samples)
{
    public bool HasKnownDates { get; init; } = true;
    public int UnknownDateCount { get; init; }
    public string SourceGroupId { get; init; } = string.Empty;
    // Observed old IDs can preserve protective choices, never action consent.
    public IReadOnlyList<string> LegacyPreferenceGroupIds { get; init; } = [];
    public IReadOnlyList<CleaningGroupCandidate> AccountFacets { get; init; } = [];
}

public sealed record CleaningUnsubscribeOption(
    string Kind,
    string Target,
    string Method,
    string Detail);

public sealed record CleaningMessageSample(
    string Id,
    string AccountId,
    string Subject,
    string Sender,
    DateTimeOffset Date,
    bool IsRead,
    bool IsFlagged)
{
    public bool HasKnownDate { get; init; } = true;
}

public interface ICleaningAssistantService
{
    Task<CleaningAssistantScanResult> ScanAsync(
        CleaningAssistantScanRequest request,
        CancellationToken cancellationToken,
        IProgress<CleaningAssistantScanProgress>? progress = null);

    Task<IReadOnlyList<CleaningAssistantRunSnapshot>> ListRecentRunsAsync(
        CancellationToken cancellationToken);
}

public sealed record CleaningAssistantRunSnapshot(
    string Id,
    DateTimeOffset GeneratedAtUtc,
    int TotalAvailable,
    int TotalScanned,
    int RawHeadersInspected,
    int GroupCount,
    IReadOnlyList<CleaningAssistantPersistedGroup> Groups);

public sealed record CleaningAssistantPersistedGroup(
    string Id,
    CleaningGroupKind Kind,
    string Title,
    int Count,
    int EligibleCount,
    int ProtectedCount,
    int UnreadCount,
    int AccountCount,
    int FolderCount,
    IReadOnlyList<string> AccountIds,
    CleaningRiskLevel Risk,
    int ConfidencePercent,
    string RecommendedAction,
    string UnsubscribeStatus,
    IReadOnlyList<string> Signals,
    IReadOnlyList<string> MessageIds,
    IReadOnlyList<CleaningUnsubscribeOption> UnsubscribeOptions);

public sealed record CleaningAssistantRunDocument(
    int SchemaVersion,
    IReadOnlyList<CleaningAssistantRunSnapshot> Runs);

public sealed class CleaningAssistantRunStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxPersistedMessageIdsPerGroup = 1_000;

    private const int MaxPersistedRuns = 20;
    private const int MaxDocumentBytes = 128 * 1024 * 1024;
    private const string RedactedUnsubscribeTarget = "[redacted unsubscribe target]";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CleaningAssistantRunStore(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "cleaning-assistant-runs.json"),
            "tapal.cleaning-assistant-runs.key.v1",
            "Tapal.CleaningAssistantRuns.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<CleaningAssistantRunSnapshot>> ListRecentAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListRecentAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<CleaningAssistantRunSnapshot>> ListRecentAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<CleaningAssistantRunDocument>(
            AppJsonSerializer.TypeInfo<CleaningAssistantRunDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion &&
                         candidate.Runs is not null &&
                         candidate.Runs.All(run => run is not null &&
                             run.Groups is not null &&
                             run.Groups.All(group => group is not null &&
                                 group.UnsubscribeOptions is not null &&
                                 group.UnsubscribeOptions.All(option => option is not null))),
            // Do not re-encrypt a legacy snapshot with raw URL tokens on read.
            legacyMigration: (_, _) => Task.CompletedTask,
            cancellationToken: cancellationToken,
            maximumFileBytes: MaxDocumentBytes);
        return document?.SchemaVersion == CurrentSchemaVersion
            ? document.Runs
                .OrderByDescending(run => run.GeneratedAtUtc)
                .Take(MaxPersistedRuns)
                .Select(RedactSnapshot)
                .ToArray()
            : [];
    }

    public Task<CleaningAssistantRunSnapshot> SaveAsync(
        CleaningAssistantScanResult result,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(result, cancellationToken), cancellationToken);

    private async Task<CleaningAssistantRunSnapshot> SaveAsyncProfileDocumentCore2(
        CleaningAssistantScanResult result,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = ToSnapshot(result);
            var runs = (await ListRecentAsync(cancellationToken))
                .Prepend(snapshot)
                .GroupBy(run => run.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderByDescending(run => run.GeneratedAtUtc)
                .Take(MaxPersistedRuns)
                .ToArray();

            var document = new CleaningAssistantRunDocument(CurrentSchemaVersion, runs);
            await fileStore.SaveAsync(
                document,
                AppJsonSerializer.TypeInfo<CleaningAssistantRunDocument>(JsonOptions),
                cancellationToken,
                maximumFileBytes: MaxDocumentBytes);
            return snapshot;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static CleaningAssistantRunSnapshot ToSnapshot(CleaningAssistantScanResult result)
    {
        var groups = result.Groups
            .Select(group => new CleaningAssistantPersistedGroup(
                group.Id,
                group.Kind,
                group.Title,
                group.Count,
                group.EligibleCount,
                group.ProtectedCount,
                group.UnreadCount,
                group.AccountCount,
                group.FolderCount,
                group.AccountIds,
                group.Risk,
                group.ConfidencePercent,
                group.RecommendedAction,
                group.UnsubscribeStatus,
                group.Signals,
                group.MessageIds.Take(MaxPersistedMessageIdsPerGroup).ToArray(),
                RedactOptions(group.UnsubscribeOptions)))
            .ToArray();

        return new CleaningAssistantRunSnapshot(
            $"scan-{result.GeneratedAtUtc:yyyyMMddHHmmssfffffff}",
            result.GeneratedAtUtc,
            result.TotalAvailable,
            result.TotalScanned,
            result.RawHeadersInspected,
            groups.Length,
            groups);
    }

    private static CleaningAssistantRunSnapshot RedactSnapshot(CleaningAssistantRunSnapshot snapshot) =>
        snapshot with
        {
            Groups = snapshot.Groups
                .Select(group => group with { UnsubscribeOptions = RedactOptions(group.UnsubscribeOptions) })
                .ToArray()
        };

    private static IReadOnlyList<CleaningUnsubscribeOption> RedactOptions(
        IReadOnlyList<CleaningUnsubscribeOption> options) =>
        options.Select(option => option with { Target = RedactedUnsubscribeTarget }).ToArray();
}

public sealed class CleaningAssistantService : ICleaningAssistantService
{
    private const int ProgressMessageInterval = 500;

    private static readonly string[] NewsletterSignals =
    [
        "newsletter", "unsubscribe", "digest", "roundup", "weekly", "monthly", "updates"
    ];

    private static readonly string[] PromotionSignals =
    [
        "sale", "discount", "offer", "coupon", "deal", "promo", "marketing", "limited time"
    ];

    private static readonly string[] NotificationSignals =
    [
        "no-reply", "noreply", "notification", "alert", "automated", "do not reply"
    ];

    private static readonly string[] ReceiptSignals =
    [
        "receipt", "order", "invoice", "payment", "subscription", "renewal", "shipped"
    ];

    private static readonly string[] CalendarNoiseSignals =
    [
        "accepted:", "declined:", "tentative:", "notification:", "calendar", "invite", "rsvp"
    ];

    private static readonly string[] WeeklyCampaignCompanionSignals =
    [
        "newsletter", "digest", "roundup", "brief", "report", "statement", "update"
    ];

    private static readonly CleaningCampaignPattern[] CampaignPatterns =
    [
        new(
            "weekly-digests",
            "Weekly digests and roundups",
            "Recurring weekly digest or roundup subjects that can be reviewed as one reading habit.",
            "Archive or mark read",
            CleaningRiskLevel.Low,
            ["weekly digest", "weekly roundup", "week in review", "this week", "weekly newsletter"],
            ["weekly digest pattern"]),
        new(
            "daily-digests",
            "Daily digests and briefings",
            "Recurring daily digest or briefing subjects that often become unread backlog.",
            "Archive or mark read",
            CleaningRiskLevel.Low,
            ["daily digest", "daily briefing", "daily roundup", "today's digest", "morning brief"],
            ["daily digest pattern"]),
        new(
            "daily-deals",
            "Daily deals and sales",
            "Repeated deal, discount, coupon, and sale campaigns that can usually be cleaned together.",
            "Archive or move to Trash",
            CleaningRiskLevel.Low,
            ["daily deal", "flash sale", "today only", "sale ends", "limited time", "discount", "coupon"],
            ["deal campaign pattern"]),
        new(
            "product-updates",
            "Product updates and release notes",
            "Product update, release-note, and what's-new campaigns that can be sampled then archived.",
            "Archive or mark read",
            CleaningRiskLevel.Low,
            ["product update", "release notes", "changelog", "what's new", "new feature"],
            ["product update pattern"]),
        new(
            "orders-and-receipts",
            "Orders, receipts, and shipments",
            "Transactional receipt and shipping patterns are grouped, but Tapal keeps them medium-risk until reviewed.",
            "Review then archive",
            CleaningRiskLevel.Medium,
            ["receipt", "invoice", "order", "payment", "shipped", "delivery", "subscription renewal"],
            ["transaction campaign pattern"]),
        new(
            "security-alerts",
            "Security and sign-in alerts",
            "Verification, sign-in, password, and account-security patterns stay protected for review.",
            "Review only",
            CleaningRiskLevel.High,
            ["security alert", "verification code", "password reset", "sign-in", "login alert", "otp", "2fa"],
            ["security alert pattern"])
    ];



    private readonly ILocalMailStore store;
    private readonly CleaningAssistantRunStore? runStore;

    public CleaningAssistantService(
        ILocalMailStore store,
        CleaningAssistantRunStore? runStore = null)
    {
        this.store = store;
        this.runStore = runStore;
    }

    public Task<IReadOnlyList<CleaningAssistantRunSnapshot>> ListRecentRunsAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListRecentRunsAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    private Task<IReadOnlyList<CleaningAssistantRunSnapshot>> ListRecentRunsAsyncProfileDocumentCore3(
        CancellationToken cancellationToken) =>
        runStore is null
            ? Task.FromResult<IReadOnlyList<CleaningAssistantRunSnapshot>>([])
            : runStore.ListRecentAsync(cancellationToken);

    public Task<CleaningAssistantScanResult> ScanAsync(
        CleaningAssistantScanRequest request,
        CancellationToken cancellationToken,
        IProgress<CleaningAssistantScanProgress>? progress = null)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ScanAsyncProfileDocumentCore4(request, cancellationToken, progress), cancellationToken);

    private async Task<CleaningAssistantScanResult> ScanAsyncProfileDocumentCore4(
        CleaningAssistantScanRequest request,
        CancellationToken cancellationToken,
        IProgress<CleaningAssistantScanProgress>? progress = null)
    {
        var pageSize = Math.Clamp(request.PageSize, 100, 5_000);
        var maxMessages = Math.Max(0, request.MaxMessages);
        var now = DateTimeOffset.UtcNow;
        var folderNames = await LoadFolderNamesAsync(cancellationToken);
        var groups = new Dictionary<string, CleaningGroupAggregate>(StringComparer.Ordinal);
        var rawHeadersInspected = 0;
        var scanned = 0;
        var totalAvailable = 0;
        var offset = 0;
        var lastReportedScanned = -1;
        void ReportProgress()
        {
            if (progress is null || scanned == lastReportedScanned)
            {
                return;
            }

            lastReportedScanned = scanned;
            progress.Report(new CleaningAssistantScanProgress(
                totalAvailable,
                scanned,
                rawHeadersInspected));
        }

        var search = new MailSearchQuery(
            Query: string.Empty,
            AccountIds: [],
            FolderId: null,
            LabelId: null,
            After: null,
            Before: null,
            UnreadOnly: false,
            FlaggedOnly: false);

        while (scanned < maxMessages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await store.SearchAsync(search, new PageRequest(offset, pageSize), cancellationToken);
            totalAvailable = (int)Math.Min(page.Total, int.MaxValue);
            if (page.Items.Count == 0)
            {
                ReportProgress();
                break;
            }

            foreach (var message in page.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (scanned >= maxMessages)
                {
                    break;
                }

                var headers = CleaningMessageHeaders.Empty;
                if (rawHeadersInspected < request.MaxRawHeaderReads)
                {
                    headers = CleaningMessageHeaders.Parse(await store.ReadRawMimeAsync(message.Id, cancellationToken));
                    rawHeadersInspected++;
                }

                AddMessageGroups(groups, message, headers, folderNames, now);
                scanned++;
                if (scanned % ProgressMessageInterval == 0)
                {
                    ReportProgress();
                }
            }

            ReportProgress();

            if (!page.HasMore)
            {
                break;
            }

            offset += page.Items.Count;
            // Cooperatively yield between large summary pages so synchronous stores never starve the UI thread.
            await Task.Yield();
        }

        var candidates = groups.Values
            .Where(group => group.Kind switch
            {
                CleaningGroupKind.Sender => group.Count >= 2,
                CleaningGroupKind.Domain => group.Count >= 3,
                CleaningGroupKind.Campaign => group.Count >= 2,
                CleaningGroupKind.Folder => group.Count >= 5,
                _ => true
            })
            .OrderByDescending(group => group.PriorityScore)
            .ThenBy(group => group.Title, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, request.MaxGroups))
            .Select(group => group.ToCandidate())
            .ToArray();

        var result = new CleaningAssistantScanResult(
            totalAvailable,
            scanned,
            rawHeadersInspected,
            DateTimeOffset.UtcNow,
            candidates);
        await store.ReplaceCleaningSearchCandidatesAsync(
            candidates
                .SelectMany(candidate => candidate.MessageIds)
                .Distinct(StringComparer.Ordinal)
                .ToArray(),
            result.GeneratedAtUtc,
            cancellationToken);
        if (runStore is not null)
        {
            try
            {
                await runStore.SaveAsync(result, cancellationToken);
            }
            catch (Exception exception) when (
                exception is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Scanning remains available while authenticated run history is held for recovery.
            }
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<string, string>> LoadFolderNamesAsync(
        CancellationToken cancellationToken)
    {
        var folders = await store.ListFoldersAsync(null, cancellationToken);
        return folders
            .GroupBy(folder => folder.Id, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.First().Name,
                StringComparer.Ordinal);
    }

    private static void AddMessageGroups(
        IDictionary<string, CleaningGroupAggregate> groups,
        MailMessageSummary message,
        CleaningMessageHeaders headers,
        IReadOnlyDictionary<string, string> folderNames,
        DateTimeOffset now)
    {
        var sender = NormalizeAddress(message.From);
        var senderDomain = NormalizeDomain(sender);
        var combined = $"{message.From} {message.Subject} {message.BodyPreview} {headers.ListId} {headers.ListUnsubscribe}";
        var riskFlags = RiskFlags(combined);
        var hasNewsletterSignal = headers.HasListSignal || ContainsAny(combined, NewsletterSignals);
        var hasPromotionSignal = ContainsAny(combined, PromotionSignals);
        var hasNotificationSignal = headers.IsAutomated || ContainsAny(combined, NotificationSignals);
        var hasReceiptSignal = ContainsAny(combined, ReceiptSignals);
        var hasCalendarSignal = ContainsAny(combined, CalendarNoiseSignals);
        var campaignPatterns = DetectCampaignPatterns(combined);
        var hasCampaignSignal = campaignPatterns.Count > 0;
        var hasBulkCleanupSignal =
            hasNewsletterSignal ||
            hasPromotionSignal ||
            hasNotificationSignal ||
            hasCalendarSignal ||
            hasCampaignSignal;
        var isOldUnread = message.HasKnownDate && !message.IsRead && message.Date < now.AddDays(-90);

        if (!string.IsNullOrWhiteSpace(headers.ListId))
        {
            var listId = headers.ListIdFieldCount == 1
                ? NormalizeListId(headers.ListId) : null;
            var legacyGroupId = $"list:{StableIdentityKey(headers.ListId, ignoreCase: true)}";
            // A separate ID namespace keeps old action choices from silently
            // applying to a newly combined subscription group.
            var groupId = listId is null
                ? legacyGroupId
                : $"list-id:{StableIdentityKey(listId, ignoreCase: false)}";
            Add(groups, groupId,
                CleaningGroupKind.MailingList,
                $"List: {ReadableListId(listId ?? headers.ListId)}",
                "Messages share mailing-list headers and can be reviewed as one subscription.",
                "Unsubscribe and archive",
                CleaningRiskLevel.Low,
                message,
                headers,
                riskFlags,
                ["List-ID header", headers.UnsubscribeSignal],
                legacyPreferenceGroupId: listId is null ? null : legacyGroupId);
        }

        if (hasNewsletterSignal)
        {
            Add(groups, "category:newsletters",
                CleaningGroupKind.Category,
                "Newsletters and subscriptions",
                "Newsletter, digest, and unsubscribe signals across all local accounts.",
                headers.HasUnsubscribe ? "Unsubscribe and archive" : "Archive or mark read",
                CleaningRiskLevel.Low,
                message,
                headers,
                riskFlags,
                ["newsletter/unsubscribe signal", headers.UnsubscribeSignal]);
        }

        if (hasPromotionSignal)
        {
            Add(groups, "category:promotions",
                CleaningGroupKind.Category,
                "Promotions and offers",
                "Marketing-style mail that usually benefits from archive, trash, or a local rule.",
                "Archive or move to Trash",
                CleaningRiskLevel.Low,
                message,
                headers,
                riskFlags,
                ["promotion keyword"]);
        }

        foreach (var campaign in campaignPatterns)
        {
            Add(groups, $"campaign:{campaign.Id}",
                CleaningGroupKind.Campaign,
                campaign.Title,
                campaign.Detail,
                campaign.RecommendedAction,
                campaign.Risk,
                message,
                headers,
                riskFlags,
                campaign.Signals.Append("campaign pattern").ToArray());
        }

        if (hasNotificationSignal)
        {
            Add(groups, "category:automated-notifications",
                CleaningGroupKind.Category,
                "Automated notifications",
                "No-reply, notification, and generated mail that can often be marked read or archived.",
                "Mark read or archive",
                CleaningRiskLevel.Low,
                message,
                headers,
                riskFlags,
                ["automated sender signal"]);
        }

        if (!string.IsNullOrWhiteSpace(senderDomain) && hasBulkCleanupSignal)
        {
            var domainAction = hasNewsletterSignal && headers.HasUnsubscribe
                ? "Unsubscribe and archive"
                : hasPromotionSignal || hasNotificationSignal
                    ? "Archive or mark read"
                    : "Review then archive";
            Add(groups, $"domain:{StableIdentityKey(senderDomain, ignoreCase: true)}",
                CleaningGroupKind.Domain,
                $"Domain: {senderDomain}",
                "Bulk-like mail from the same sender domain across accounts and folders.",
                domainAction,
                hasReceiptSignal ? CleaningRiskLevel.Medium : CleaningRiskLevel.Low,
                message,
                headers,
                riskFlags,
                ["sender domain", "bulk cleanup signal"]);
        }

        if (!string.IsNullOrWhiteSpace(message.FolderId) && hasBulkCleanupSignal)
        {
            var folderName = folderNames.TryGetValue(message.FolderId, out var name) && !string.IsNullOrWhiteSpace(name)
                ? name
                : message.FolderId;
            Add(groups, $"folder-noise:{StableIdentityKey(message.FolderId, ignoreCase: false)}",
                CleaningGroupKind.Folder,
                $"Cleanup in {folderName}",
                "This folder contains newsletter, promotion, notification, or calendar-noise signals that can be reviewed together.",
                "Review then archive",
                CleaningRiskLevel.Medium,
                message,
                headers,
                riskFlags,
                ["folder cleanup pressure"]);
        }

        if (hasCalendarSignal)
        {
            Add(groups, "category:calendar-noise",
                CleaningGroupKind.Category,
                "Calendar noise",
                "Invite replies and calendar notifications are often safe to archive after review.",
                "Archive",
                CleaningRiskLevel.Low,
                message,
                headers,
                riskFlags,
                ["calendar or RSVP signal"]);
        }

        if (hasReceiptSignal)
        {
            Add(groups, "category:receipts",
                CleaningGroupKind.Category,
                "Receipts and order updates",
                "Transactional mail can be grouped, but Tapal treats it as medium risk until reviewed.",
                "Review then archive",
                CleaningRiskLevel.Medium,
                message,
                headers,
                riskFlags,
                ["receipt/order/payment signal"]);
        }

        if (isOldUnread)
        {
            Add(groups, "category:old-unread",
                CleaningGroupKind.OldUnread,
                "Old unread mail",
                "Unread mail older than 90 days that may be safe to mark read after sampling.",
                "Mark read",
                CleaningRiskLevel.Medium,
                message,
                headers,
                riskFlags,
                ["older than 90 days", "unread"]);
        }

        if (message.HasAttachments)
        {
            Add(groups, "category:attachments",
                CleaningGroupKind.Attachment,
                "Messages with attachments",
                "Attachment-bearing mail should be reviewed before cleanup because it may hold records.",
                "Review only",
                CleaningRiskLevel.Medium,
                message,
                headers,
                riskFlags,
                ["attachment present"]);
        }

        if (riskFlags.Count > 0)
        {
            Add(groups, "review:high-risk",
                CleaningGroupKind.Review,
                "Protected high-risk mail",
                "Finance, legal, medical, security, job, family, or government signals block destructive cleanup.",
                "Review only",
                CleaningRiskLevel.High,
                message,
                headers,
                riskFlags,
                riskFlags);
        }

        if (!string.IsNullOrWhiteSpace(sender))
        {
            var senderTitle = string.IsNullOrWhiteSpace(senderDomain)
                ? sender
                : $"{sender} ({senderDomain})";
            var senderAction = hasNewsletterSignal && headers.HasUnsubscribe
                ? "Unsubscribe and archive"
                : hasPromotionSignal || hasNotificationSignal
                    ? "Archive or mark read"
                    : "Review";
            Add(groups, $"sender:{StableIdentityKey(sender, ignoreCase: true)}",
                CleaningGroupKind.Sender,
                $"From {senderTitle}",
                "Repeated sender group. User can turn an approved decision into a local rule later.",
                senderAction,
                hasReceiptSignal ? CleaningRiskLevel.Medium : CleaningRiskLevel.Low,
                message,
                headers,
                riskFlags,
                ["sender grouping"]);
        }
    }

    private static void Add(
        IDictionary<string, CleaningGroupAggregate> groups,
        string id,
        CleaningGroupKind kind,
        string title,
        string detail,
        string recommendedAction,
        CleaningRiskLevel baseRisk,
        MailMessageSummary message,
        CleaningMessageHeaders headers,
        IReadOnlyList<string> riskFlags,
        IReadOnlyList<string> signals,
        string? legacyPreferenceGroupId = null)
    {
        if (!groups.TryGetValue(id, out var group))
        {
            group = new CleaningGroupAggregate(id, kind, title, detail, recommendedAction, baseRisk);
            groups[id] = group;
        }

        group.Add(message, headers, riskFlags, signals, legacyPreferenceGroupId);
    }

    private static IReadOnlyList<string> RiskFlags(string value) =>
        OriginalCleaningProtectionPolicy.RiskFlags(value);

    private static bool ContainsAny(string value, IEnumerable<string> signals) =>
        signals.Any(signal => value.Contains(signal, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeAddress(string value)
    {
        var start = value.IndexOf('<', StringComparison.Ordinal);
        var end = value.IndexOf('>', StringComparison.Ordinal);
        var address = start >= 0 && end > start ? value[(start + 1)..end] : value;
        return address.Trim().Trim('"').ToLowerInvariant();
    }

    private static string NormalizeDomain(string address)
    {
        var at = address.LastIndexOf('@');
        return at < 0 || at == address.Length - 1 ? string.Empty : address[(at + 1)..].ToLowerInvariant();
    }

    private static string StableIdentityKey(string value, bool ignoreCase)
    {
        // Lossy punctuation replacement merged distinct senders, domains,
        // list IDs and folder IDs into one actionable group.
        var identity = ignoreCase ? value.Trim().ToLowerInvariant() : value;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private static string? NormalizeListId(string value)
    {
        var start = value.IndexOf('<', StringComparison.Ordinal);
        var end = start < 0 ? -1 : value.IndexOf('>', start + 1);
        if (start < 0 || end < 0 ||
            value.IndexOf('<', start + 1) >= 0 || value.IndexOf('>', end + 1) >= 0 ||
            !string.IsNullOrWhiteSpace(value[(end + 1)..]))
            return null;

        // RFC 2919: compare the bracketed dot-atom identifier without
        // internal folding whitespace; at most 255 ASCII octets.
        const string atomPunctuation = "!#$%&'*+-/=?^_`{|}~";
        Span<char> identifier = stackalloc char[255];
        var length = 0;
        var needsAtom = true;
        var hasDot = false;
        foreach (var character in value.AsSpan(start + 1, end - start - 1))
        {
            if (character is ' ' or '\t')
                continue;
            if (character == '.')
            {
                if (needsAtom) return null;
                needsAtom = true;
                hasDot = true;
            }
            else
            {
                if (!char.IsAsciiLetterOrDigit(character) &&
                    !atomPunctuation.Contains(character))
                    return null;
                needsAtom = false;
            }
            if (length == identifier.Length) return null;
            identifier[length++] = char.ToLowerInvariant(character);
        }
        return hasDot && !needsAtom ? new string(identifier[..length]) : null;
    }

    private static string ReadableListId(string value)
    {
        var trimmed = value.Trim().Trim('<', '>');
        var at = trimmed.IndexOf('@', StringComparison.Ordinal);
        return at > 0 ? trimmed[..at] : trimmed;
    }

    private sealed record CleaningMessageHeaders(
        string ListId,
        string ListUnsubscribe,
        string ListUnsubscribePost,
        string AutoSubmitted,
        string Precedence)
    {
        public static CleaningMessageHeaders Empty { get; } = new(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

        public bool HasListSignal =>
            !string.IsNullOrWhiteSpace(ListId) ||
            !string.IsNullOrWhiteSpace(ListUnsubscribe);

        public bool HasUnsubscribe => !string.IsNullOrWhiteSpace(ListUnsubscribe);

        public bool HasOneClickUnsubscribe =>
            HasUnsubscribe &&
            string.Equals(ListUnsubscribePost.Trim(), "List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase);

        public bool IsAutomated =>
            AutoSubmitted.Contains("auto", StringComparison.OrdinalIgnoreCase) ||
            Precedence.Contains("bulk", StringComparison.OrdinalIgnoreCase) ||
            Precedence.Contains("list", StringComparison.OrdinalIgnoreCase);

        public string UnsubscribeSignal =>
            HasOneClickUnsubscribe
                ? "RFC 8058 one-click unsubscribe"
                : ListUnsubscribe.Contains("mailto:", StringComparison.OrdinalIgnoreCase)
                    ? "mailto unsubscribe header"
                    : ListUnsubscribe.Contains("http", StringComparison.OrdinalIgnoreCase)
                        ? "web unsubscribe header"
                        : HasUnsubscribe
                            ? "unsubscribe header"
                            : "no unsubscribe header";

        public IReadOnlyList<CleaningUnsubscribeOption> UnsubscribeOptions =>
            ParseUnsubscribeOptions();

        public int ListIdFieldCount { get; init; }

        public static CleaningMessageHeaders Parse(string? rawMime)
        {
            var fields = CleaningMimeHeaderFields.ParseAdvisory(rawMime);
            if (ReferenceEquals(fields, CleaningMimeHeaderFields.Empty)) return Empty;
            return new(fields.ListId, fields.ListUnsubscribe, fields.ListUnsubscribePost,
                fields.AutoSubmitted, fields.Precedence) { ListIdFieldCount = fields.ListIdFieldCount };
        }

        private IReadOnlyList<CleaningUnsubscribeOption> ParseUnsubscribeOptions()
        {
            if (string.IsNullOrWhiteSpace(ListUnsubscribe))
            {
                return [];
            }

            var options = new List<CleaningUnsubscribeOption>();
            foreach (var target in ParseListUnsubscribeTargets(ListUnsubscribe))
            {
                if (target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    options.Add(new CleaningUnsubscribeOption(
                        "Mailto",
                        target,
                        "Prepare unsubscribe email",
                        "Tapal can prepare a visible unsubscribe message before sending."));
                    continue;
                }

                if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Uri.TryCreate(target, UriKind.Absolute, out var webUri) ||
                        webUri.Scheme != Uri.UriSchemeHttp && webUri.Scheme != Uri.UriSchemeHttps)
                    {
                        continue;
                    }

                    var oneClick = HasOneClickUnsubscribe &&
                        CleaningUnsubscribeService.TryGetAdmissibleOneClickUri(target, out _);
                    options.Add(new CleaningUnsubscribeOption(
                        oneClick ? "One-click" : "Web",
                        target,
                        oneClick ? "POST List-Unsubscribe=One-Click" : "Open unsubscribe URL",
                        oneClick
                            ? "RFC 8058 allows a one-click POST after explicit user approval."
                            : "This link requires manual review; Tapal will not send a one-click POST or scrape the page."));
                }
            }

            return options
                // An unsubscribe URL's path and opaque token can be case-sensitive.
                .GroupBy(option => $"{option.Kind}:{option.Target}", StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(5)
                .ToArray();
        }

        private static IReadOnlyList<string> ParseListUnsubscribeTargets(string value) =>
            Tapal.Mime.MimeUnsubscribeHeaderObservation.ReadAdvisoryTargets(value);

        /// <summary>
        /// Evaluates RFC 8058 Section 3–4 authenticated one-click eligibility: requires a single
        /// unambiguous List-Unsubscribe-Post=One-Click header, an admitted public HTTPS URL, and a
        /// DKIM-Signature whose h= tag explicitly signs both list-unsubscribe and list-unsubscribe-post
        /// (rejecting Authentication-Results-only strings without DKIM-Signature), with optional
        /// cryptographic DKIM verification via MimeKit.
        /// </summary>
        public static AuthenticatedOneClickEligibilityVerdict EvaluateAuthenticatedOneClickEligibility(
            string? rawMime,
            bool hasExplicitConsent,
            MimeKit.Cryptography.IDkimPublicKeyLocator? publicKeyLocator = null,
            bool cryptographicSignatureAlreadyVerified = false)
        {
            if (string.IsNullOrWhiteSpace(rawMime))
            {
                return new(false, null, "[no target]", false, false, false, "empty_mime");
            }

            var headers = Parse(rawMime);
            var rawHeaderBlock = ExtractRawHeaderBlock(rawMime);
            var dkimHeaders = ExtractUnfoldedHeaderValues(rawHeaderBlock, "DKIM-Signature");
            var postHeaders = ExtractUnfoldedHeaderValues(rawHeaderBlock, "List-Unsubscribe-Post");

            var options = headers.UnsubscribeOptions;
            var hasWebManual = options.Any(o => o.Kind is "Web" or "One-click");
            var hasMailto = options.Any(o => o.Kind == "Mailto");

            if (postHeaders.Count != 1 ||
                !string.Equals(postHeaders[0].Trim(), "List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase))
            {
                return new(false, null, RedactTargets(options), false, hasWebManual, hasMailto, "missing_or_ambiguous_list_unsubscribe_post");
            }

            var publicHttpsTargets = ParseListUnsubscribeTargets(headers.ListUnsubscribe)
                .Where(t => CleaningUnsubscribeService.TryGetAdmissibleOneClickUri(t, out _))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (publicHttpsTargets.Length != 1)
            {
                return new(false, null, RedactTargets(options), false, hasWebManual, hasMailto, "missing_or_ambiguous_public_https_target");
            }

            if (dkimHeaders.Count == 0)
            {
                return new(false, null, "[redacted unsubscribe target]", false, hasWebManual, hasMailto, "missing_dkim_signature");
            }

            var hasCoveredDkimTags = dkimHeaders.Any(HasRequiredRfc8058DkimCoverage);
            if (!hasCoveredDkimTags)
            {
                return new(false, null, "[redacted unsubscribe target]", false, hasWebManual, hasMailto, "dkim_h_tag_missing_list_unsubscribe_coverage");
            }

            var cryptoVerified = cryptographicSignatureAlreadyVerified;
            if (!cryptoVerified && publicKeyLocator is not null)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(rawMime));
                var message = MimeKit.MimeMessage.Load(stream);
                var verifier = new MimeKit.Cryptography.DkimVerifier(publicKeyLocator);
                var dkimSigs = message.Headers.Where(h => string.Equals(h.Field, "DKIM-Signature", StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach (var sig in dkimSigs)
                {
                    if (HasRequiredRfc8058DkimCoverage(sig.Value) && verifier.Verify(message, sig))
                    {
                        cryptoVerified = true;
                        break;
                    }
                }
            }

            if (!cryptoVerified && publicKeyLocator is not null)
            {
                return new(false, null, "[redacted unsubscribe target]", false, hasWebManual, hasMailto, "dkim_cryptographic_verification_failed");
            }

            if (!hasExplicitConsent)
            {
                return new(false, publicHttpsTargets[0], "[redacted unsubscribe target]", true, hasWebManual, hasMailto, "explicit_user_consent_required");
            }

            return new(
                IsEligible: publicKeyLocator is not null || cryptographicSignatureAlreadyVerified,
                AdmittedTarget: publicHttpsTargets[0],
                RedactedTargetSummary: "[redacted unsubscribe target]",
                HasDkimHeaderCoverage: true,
                PreservesManualWebFallback: hasWebManual,
                PreservesEditableMailtoFallback: hasMailto,
                RefusalReason: publicKeyLocator is null && !cryptographicSignatureAlreadyVerified
                    ? "offline_header_coverage_only_live_dkim_key_lookup_pending"
                    : null);
        }

        private static bool HasRequiredRfc8058DkimCoverage(string dkimValue)
        {
            string? version = null, domain = null, selector = null, bodyHash = null, sigBytes = null, signedHeaders = null;
            foreach (var part in dkimValue.Split(';'))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var key = part[..eq].Trim().ToLowerInvariant();
                var val = part[(eq + 1)..].Trim();
                switch (key)
                {
                    case "v": version = val; break;
                    case "d": domain = val; break;
                    case "s": selector = val; break;
                    case "bh": bodyHash = val; break;
                    case "b": sigBytes = val; break;
                    case "h": signedHeaders = val; break;
                }
            }

            if (version != "1" ||
                string.IsNullOrWhiteSpace(domain) ||
                string.IsNullOrWhiteSpace(selector) ||
                string.IsNullOrWhiteSpace(bodyHash) ||
                string.IsNullOrWhiteSpace(sigBytes) ||
                string.IsNullOrWhiteSpace(signedHeaders))
            {
                return false;
            }

            var headerTokens = signedHeaders.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var coversUnsub = headerTokens.Any(t => string.Equals(t, "list-unsubscribe", StringComparison.OrdinalIgnoreCase));
            var coversPost = headerTokens.Any(t => string.Equals(t, "list-unsubscribe-post", StringComparison.OrdinalIgnoreCase));
            return coversUnsub && coversPost;
        }

        private static string ExtractRawHeaderBlock(string rawMime)
        {
            var crlfcrlf = rawMime.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (crlfcrlf >= 0) return rawMime[..crlfcrlf];
            var lflf = rawMime.IndexOf("\n\n", StringComparison.Ordinal);
            return lflf >= 0 ? rawMime[..lflf] : rawMime;
        }

        private static List<string> ExtractUnfoldedHeaderValues(string headerBlock, string targetName)
        {
            var results = new List<string>();
            string? currentName = null;
            var currentVal = new StringBuilder();
            foreach (var rawLine in headerBlock.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (rawLine.Length == 0) break;
                if ((rawLine[0] == ' ' || rawLine[0] == '\t') && currentName is not null)
                {
                    currentVal.Append(' ').Append(rawLine.Trim());
                    continue;
                }
                if (string.Equals(currentName, targetName, StringComparison.OrdinalIgnoreCase))
                    results.Add(currentVal.ToString());
                var colon = rawLine.IndexOf(':');
                if (colon <= 0)
                {
                    currentName = null;
                    currentVal.Clear();
                    continue;
                }
                currentName = rawLine[..colon].Trim();
                currentVal.Clear().Append(rawLine[(colon + 1)..].Trim());
            }
            if (string.Equals(currentName, targetName, StringComparison.OrdinalIgnoreCase))
                results.Add(currentVal.ToString());
            return results;
        }

        private static string RedactTargets(IReadOnlyList<CleaningUnsubscribeOption> options) =>
            options.Count == 0 ? "[no target]" : "[redacted unsubscribe target]";
    }

    public sealed record AuthenticatedOneClickEligibilityVerdict(
        bool IsEligible,
        string? AdmittedTarget,
        string RedactedTargetSummary,
        bool HasDkimHeaderCoverage,
        bool PreservesManualWebFallback,
        bool PreservesEditableMailtoFallback,
        string? RefusalReason);

    public static AuthenticatedOneClickEligibilityVerdict EvaluateAuthenticatedOneClickEligibility(
        string? rawMime,
        bool hasExplicitConsent,
        MimeKit.Cryptography.IDkimPublicKeyLocator? publicKeyLocator = null,
        bool cryptographicSignatureAlreadyVerified = false) =>
        CleaningMessageHeaders.EvaluateAuthenticatedOneClickEligibility(
            rawMime,
            hasExplicitConsent,
            publicKeyLocator,
            cryptographicSignatureAlreadyVerified);

    private sealed class CleaningGroupAggregate
    {
        private readonly HashSet<string> messageIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> legacyPreferenceGroupIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CleaningGroupAggregate> accountFacets = new(StringComparer.Ordinal);
        private readonly bool isAccountFacet;
        private readonly string sourceGroupId;
        private readonly HashSet<string> protectedMessageIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> accountIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> folderIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> signals = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CleaningUnsubscribeOption> unsubscribeOptions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> eligibleUnsubscribeOptionCounts = new(StringComparer.Ordinal);
        private readonly List<CleaningMessageSample> samples = [];
        private int unknownDateCount;
        private int highRiskCount;
        private int unsubscribeCount;
        private int eligibleUnsubscribeCount;
        private int oneClickUnsubscribeCount;
        private DateTimeOffset oldest = DateTimeOffset.MaxValue;
        private DateTimeOffset newest = DateTimeOffset.MinValue;

        public CleaningGroupAggregate(
            string id,
            CleaningGroupKind kind,
            string title,
            string detail,
            string recommendedAction,
            CleaningRiskLevel baseRisk,
            bool isAccountFacet = false,
            string? sourceGroupId = null)
        {
            this.isAccountFacet = isAccountFacet;
            this.sourceGroupId = sourceGroupId ?? id;
            Id = id;
            Kind = kind;
            Title = title;
            Detail = detail;
            RecommendedAction = recommendedAction;
            BaseRisk = baseRisk;
        }

        public string Id { get; }

        public CleaningGroupKind Kind { get; }

        public string Title { get; }

        public string Detail { get; }

        public string RecommendedAction { get; }

        public CleaningRiskLevel BaseRisk { get; }

        public int Count => messageIds.Count;

        public int ProtectedCount => protectedMessageIds.Count;

        public int EligibleCount => Kind == CleaningGroupKind.Review
            ? 0
            : Math.Max(0, Count - ProtectedCount);

        public int UnreadCount { get; private set; }

        public int PriorityScore =>
            Count * KindWeight +
            (unsubscribeCount > 0 ? 35 : 0) +
            (oneClickUnsubscribeCount > 0 ? 20 : 0) -
            (Risk == CleaningRiskLevel.High ? 50 : 0);

        private int KindWeight => Kind switch
        {
            CleaningGroupKind.MailingList => 12,
            CleaningGroupKind.Campaign => 11,
            CleaningGroupKind.Category => 10,
            CleaningGroupKind.Review => 8,
            CleaningGroupKind.Sender => 7,
            CleaningGroupKind.Domain => 6,
            CleaningGroupKind.OldUnread => 5,
            CleaningGroupKind.Attachment => 4,
            CleaningGroupKind.Folder => 4,
            _ => 5
        };

        private CleaningRiskLevel Risk =>
            Kind == CleaningGroupKind.Review || highRiskCount >= Count && Count > 0
                ? CleaningRiskLevel.High
                : highRiskCount > 0 || BaseRisk == CleaningRiskLevel.Medium
                    ? CleaningRiskLevel.Medium
                    : BaseRisk;

        public void Add(
            MailMessageSummary message,
            CleaningMessageHeaders headers,
            IReadOnlyList<string> riskFlags,
            IReadOnlyList<string> groupSignals,
            string? legacyPreferenceGroupId = null)
        {
            if (!messageIds.Add(message.Id))
            {
                return;
            }

            if (legacyPreferenceGroupId is not null)
                legacyPreferenceGroupIds.Add(legacyPreferenceGroupId);
            accountIds.Add(message.AccountId);
            if (!isAccountFacet)
            {
                if (!accountFacets.TryGetValue(message.AccountId, out var facet))
                {
                    var identity = $"{Id.Length}:{Id}{message.AccountId.Length}:{message.AccountId}";
                    var facetId = "cleaning-account-" + Convert.ToHexString(
                        SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
                    facet = new CleaningGroupAggregate(
                        facetId, Kind, Title, Detail, RecommendedAction, BaseRisk,
                        isAccountFacet: true, sourceGroupId: Id);
                    accountFacets.Add(message.AccountId, facet);
                }

                facet.Add(message, headers, riskFlags, groupSignals, legacyPreferenceGroupId);
            }
            folderIds.Add(message.FolderId);
            if (!message.IsRead)
            {
                UnreadCount++;
            }

            if (message.HasKnownDate)
            {
                oldest = message.Date < oldest ? message.Date : oldest;
                newest = message.Date > newest ? message.Date : newest;
            }
            else
            {
                unknownDateCount++;
            }
            var isHighRisk = riskFlags.Count > 0;
            if (headers.HasUnsubscribe)
            {
                unsubscribeCount++;
                if (!isHighRisk)
                {
                    eligibleUnsubscribeCount++;
                    foreach (var option in headers.UnsubscribeOptions)
                    {
                        var key = $"{option.Kind}:{option.Target}";
                        unsubscribeOptions.TryAdd(key, option);
                        eligibleUnsubscribeOptionCounts[key] =
                            eligibleUnsubscribeOptionCounts.GetValueOrDefault(key) + 1;
                    }
                }
            }

            if (headers.HasOneClickUnsubscribe && !isHighRisk &&
                headers.UnsubscribeOptions.Any(option => option.Kind == "One-click"))
            {
                oneClickUnsubscribeCount++;
            }

            foreach (var signal in groupSignals.Where(signal => !string.IsNullOrWhiteSpace(signal)))
            {
                signals.Add(signal);
            }

            foreach (var risk in riskFlags)
            {
                signals.Add($"risk: {risk}");
            }

            if (isHighRisk)
            {
                highRiskCount++;
                protectedMessageIds.Add(message.Id);
            }

            // Review samples use safe metadata only. Protected messages remain
            // counted and explained through risk signals, never sampled.
            if (!isHighRisk && samples.Count < 5)
            {
                samples.Add(new CleaningMessageSample(
                    message.Id,
                    message.AccountId,
                    string.IsNullOrWhiteSpace(message.Subject) ? "(No subject)" : message.Subject,
                    message.From,
                    message.Date,
                    message.IsRead,
                    message.IsFlagged) { HasKnownDate = message.HasKnownDate });
            }
        }

        public CleaningGroupCandidate ToCandidate()
        {
            // A group action and its follow-up cleanup cover every eligible row.
            // Offer a target only when every such row carried that exact target.
            CleaningUnsubscribeOption[] sharedOptions = EligibleCount == 0
                ? []
                : unsubscribeOptions
                    .Where(option => eligibleUnsubscribeOptionCounts[option.Key] == EligibleCount)
                    .Select(option => option.Value)
                    .ToArray();
            var confidence = Math.Clamp(45 + Count * 3 + signals.Count * 5 + oneClickUnsubscribeCount * 5, 45, 96);
            var action = EligibleCount == 0 ? "Review only" : RecommendedAction;
            var unsubscribeStatus = sharedOptions.Any(option => option.Kind == "One-click")
                ? $"{EligibleCount.ToString(CultureInfo.InvariantCulture)} eligible one-click candidate(s) share one target"
                : sharedOptions.Length > 0
                    ? $"{EligibleCount.ToString(CultureInfo.InvariantCulture)} eligible unsubscribe candidate(s) share a target"
                    : eligibleUnsubscribeCount > 0
                        ? $"{eligibleUnsubscribeCount.ToString(CultureInfo.InvariantCulture)} eligible unsubscribe header candidate(s); no shared target for the eligible group"
                        : unsubscribeCount > 0
                            ? "Unsubscribe headers were found only on protected messages"
                            : "No unsubscribe header detected";
            var orderedSignals = signals
                .OrderBy(signal => signal, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();
            var evidenceSummary = BuildEvidenceSummary(action, unsubscribeStatus, orderedSignals);

            return new CleaningGroupCandidate(
                Id,
                Kind,
                Title,
                Detail,
                evidenceSummary,
                Count,
                EligibleCount,
                ProtectedCount,
                UnreadCount,
                accountIds.Count,
                folderIds.Count,
                accountIds.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                Count == unknownDateCount ? DateTimeOffset.UnixEpoch : oldest,
                Count == unknownDateCount ? DateTimeOffset.UnixEpoch : newest,
                Risk,
                confidence,
                action,
                unsubscribeStatus,
                orderedSignals,
                messageIds.ToArray(),
                Kind == CleaningGroupKind.Review
                    ? []
                    : messageIds.Except(protectedMessageIds, StringComparer.Ordinal).ToArray(),
                protectedMessageIds.ToArray(),
                sharedOptions,
                samples.ToArray())
            {
                HasKnownDates = Count > unknownDateCount,
                UnknownDateCount = unknownDateCount,
                SourceGroupId = sourceGroupId,
                LegacyPreferenceGroupIds = legacyPreferenceGroupIds.Order(StringComparer.Ordinal).ToArray(),
                AccountFacets = isAccountFacet
                    ? []
                    : accountFacets.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => pair.Value.ToCandidate()).ToArray()
            };
        }

        private string BuildEvidenceSummary(
            string action,
            string unsubscribeStatus,
            IReadOnlyList<string> orderedSignals)
        {
            var parts = new List<string>
            {
                $"{BuildEvidenceLead()} across {Count.ToString(CultureInfo.InvariantCulture)} message(s), {accountIds.Count.ToString(CultureInfo.InvariantCulture)} account(s), and {folderIds.Count.ToString(CultureInfo.InvariantCulture)} folder(s)"
            };

            var nonRiskSignals = orderedSignals
                .Where(signal => !signal.StartsWith("risk:", StringComparison.OrdinalIgnoreCase))
                .Select(ReadableSignal)
                .Where(signal => !string.IsNullOrWhiteSpace(signal))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToArray();
            if (nonRiskSignals.Length > 0)
            {
                parts.Add($"signals: {string.Join(", ", nonRiskSignals)}");
            }

            if (unsubscribeCount > 0)
            {
                parts.Add(unsubscribeStatus);
            }

            if (ProtectedCount > 0)
            {
                var riskSignals = orderedSignals
                    .Where(signal => signal.StartsWith("risk:", StringComparison.OrdinalIgnoreCase))
                    .Select(signal => signal["risk:".Length..].Trim())
                    .Where(signal => !string.IsNullOrWhiteSpace(signal))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(3)
                    .ToArray();
                var riskText = riskSignals.Length == 0
                    ? "protected-category signals"
                    : string.Join(", ", riskSignals);
                parts.Add($"{ProtectedCount.ToString(CultureInfo.InvariantCulture)} protected message(s) skipped because of {riskText}");
            }

            parts.Add(EligibleCount == 0
                ? "recommendation: review only until the user opens the messages"
                : $"recommendation: {action} for {EligibleCount.ToString(CultureInfo.InvariantCulture)} eligible message(s)");

            return string.Join(". ", parts) + ".";
        }

        private string BuildEvidenceLead() => Kind switch
        {
            CleaningGroupKind.MailingList => "Grouped by subscription headers",
            CleaningGroupKind.Sender => "Grouped by repeated sender",
            CleaningGroupKind.Domain => "Grouped by repeated sender domain",
            CleaningGroupKind.Campaign => "Grouped by repeated campaign wording",
            CleaningGroupKind.Category => "Grouped by category signals",
            CleaningGroupKind.Folder => "Grouped by cleanup signals concentrated in one folder",
            CleaningGroupKind.OldUnread => "Grouped by old unread mail",
            CleaningGroupKind.Attachment => "Grouped by attachment-heavy mail",
            CleaningGroupKind.Review => "Grouped by protected risk signals",
            _ => "Grouped by local cleanup signals"
        };

        private static string ReadableSignal(string signal) =>
            signal switch
            {
                "campaign pattern" => "campaign pattern",
                _ => signal
            };
    }

    private sealed record CleaningCampaignPattern(
        string Id,
        string Title,
        string Detail,
        string RecommendedAction,
        CleaningRiskLevel Risk,
        IReadOnlyList<string> MatchSignals,
        IReadOnlyList<string> Signals);

    private static IReadOnlyList<CleaningCampaignPattern> DetectCampaignPatterns(string value) =>
        CampaignPatterns
            .Where(pattern => MatchesCampaignPattern(value, pattern))
            .Take(2)
            .ToArray();

    private static bool MatchesCampaignPattern(string value, CleaningCampaignPattern pattern) =>
        ContainsAny(value, pattern.MatchSignals) ||
        pattern.Id == "weekly-digests" &&
        value.Contains("weekly", StringComparison.OrdinalIgnoreCase) &&
        ContainsAny(value, WeeklyCampaignCompanionSignals);
}
