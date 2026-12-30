using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Import.Thunderbird;
using Tapal.Platform;
using Tapal.Release;

namespace Tapal.App.Services;

public sealed record DiagnosticsBundleResult(
    int AccountCount,
    int CrashCount,
    int AuditEventCount,
    int NotificationReceiptCount,
    string Path,
    string Message);

public sealed record DiagnosticsBundleDocument(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    string ProductVersion,
    string BuildChannel,
    string OperatingSystem,
    IReadOnlyList<DiagnosticsAccount> Accounts,
    IReadOnlyList<DiagnosticsAuditEvent> AgentAudit,
    IReadOnlyList<DiagnosticsNotificationReceipt> NotificationReceipts,
    IReadOnlyList<DiagnosticsImportRun> ImportRuns,
    IReadOnlyList<SanitizedCrashDiagnostic> CrashDiagnostics,
    IReadOnlyList<RedactedThunderbirdDiagnosticEntry>? ThunderbirdDiagnostics = null,
    IReadOnlyList<RedactedThunderbirdRuleReviewEntry>? ThunderbirdRuleReviews = null);

public sealed record DiagnosticsNotificationReceipt(
    DateTimeOffset OccurredAtUtc,
    string EventFingerprint,
    NotificationPolicyCategory Category,
    NotificationReceiptStatus Status,
    NotificationReceiptReasonCode ReasonCode,
    string Reason,
    string PrivacyMode,
    string Route,
    NotificationAuthorizationStatus AuthorizationStatus,
    bool IsUserInitiated);

public sealed record DiagnosticsImportRun(
    string RunFingerprint,
    ImportRunKind Kind,
    ImportRunOutcome Outcome,
    int ImportedCount,
    int SkippedCount,
    int ReviewCount,
    bool IsPending,
    bool IsDelivered,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record DiagnosticsAccount(
    string AccountFingerprint,
    string DisplayName,
    string ProviderProfileId,
    string IncomingHost,
    int IncomingPort,
    string IncomingSecurity,
    string OutgoingHost,
    int OutgoingPort,
    string OutgoingSecurity,
    DiagnosticsSyncHealth? Health,
    IReadOnlyList<DiagnosticsSyncTimelineEntry> SyncTimeline);

public sealed record DiagnosticsSyncHealth(
    SyncHealthState State,
    DateTimeOffset? LastSuccessfulSync,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? NextRetryAt,
    string UserAction,
    string LastError,
    string RetryStatus,
    int ConsecutiveFailureCount);

public sealed record DiagnosticsSyncTimelineEntry(
    DateTimeOffset OccurredAt,
    SyncHealthState State,
    string Summary,
    string UserAction,
    DateTimeOffset? NextRetryAt,
    string RetryStatus);

public sealed record DiagnosticsAuditEvent(
    DateTimeOffset Timestamp,
    string ClientFingerprint,
    string ClientDisplayName,
    string Surface,
    string Action,
    string Outcome,
    string Detail);

public sealed class DiagnosticsBundleService
{
    public const int CurrentSchemaVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AccountConfigurationStore configurationStore;
    private readonly IAgentAuditStore agentAuditStore;
    private readonly ICrashDiagnosticsSink crashDiagnosticsSink;
    private readonly NotificationReceiptStore? notificationReceiptStore;
    private readonly ImportRunOutcomeStore? importRunOutcomeStore;

    public DiagnosticsBundleService(
        IPlatformServices platformServices,
        AccountConfigurationStore configurationStore,
        IAgentAuditStore agentAuditStore,
        ICrashDiagnosticsSink crashDiagnosticsSink,
        NotificationReceiptStore? notificationReceiptStore = null,
        ImportRunOutcomeStore? importRunOutcomeStore = null,
        global::Innvt.Framework.Abstractions.Storage.IExistingPrivateDiagnosticRootFactory? existingDiagnosticRootFactory = null)
    {
        this.configurationStore = configurationStore;
        this.agentAuditStore = agentAuditStore;
        this.crashDiagnosticsSink = crashDiagnosticsSink;
        this.notificationReceiptStore = notificationReceiptStore;
        this.importRunOutcomeStore = importRunOutcomeStore;
        this.existingDiagnosticRootFactory = existingDiagnosticRootFactory;
        logsDirectory = platformServices.Paths.LogsDirectory;
        DefaultBundlePath = Path.Combine(
            logsDirectory,
            "tapal-diagnostics-bundle.json");
    }

    public string DefaultBundlePath { get; }
    private readonly global::Innvt.Framework.Abstractions.Storage.IExistingPrivateDiagnosticRootFactory? existingDiagnosticRootFactory;
    private readonly string logsDirectory;

    public bool HasExistingDiagnosticRootFactory => existingDiagnosticRootFactory is not null;

    public Task<TapalBoundedStagingResult<bool>> StageBoundedExportPayloadAsync(
        ReadOnlyMemory<byte> utf8Payload,
        int capacity,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> consumer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var service = new TapalBoundedStreamReconciliationService();
        return service.StageAndConsumeOnceAsync<bool>(
            utf8Payload,
            capacity,
            async (bytes, token) =>
            {
                await consumer(bytes, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public global::Innvt.Framework.Abstractions.Storage.IRetainedDiagnosticReadRoot PrepareExistingDiagnosticLogsRoot(
        global::Innvt.Framework.Abstractions.Storage.DiagnosticReadRequest firstRequest,
        global::Innvt.Framework.Abstractions.Storage.DiagnosticReadRequest secondRequest,
        global::Innvt.Framework.Abstractions.Storage.IOriginalDiagnosticReadOperation originalOperation)
    {
        ArgumentNullException.ThrowIfNull(firstRequest);
        ArgumentNullException.ThrowIfNull(secondRequest);
        ArgumentNullException.ThrowIfNull(originalOperation);
        if (existingDiagnosticRootFactory is null)
        {
            throw new InvalidOperationException("No existing-only private diagnostic root factory is registered on this platform.");
        }

        return existingDiagnosticRootFactory.PrepareRoot(logsDirectory, firstRequest, secondRequest, originalOperation);
    }

    public DiagnosticsExportDisclosure BuildPreExportDisclosure(
        int configuredAccountCount,
        int auditEventCount,
        int notificationReceiptCount,
        int importRunCount,
        int crashEventCount) =>
        new(
            IncludedInformation:
            [
                $"{configuredAccountCount} configured account fingerprint(s), security mode, and redacted sync health/timeline counts",
                $"{auditEventCount} helper audit event(s) with SHA-256 client fingerprints and redacted detail notices",
                $"{notificationReceiptCount} normalized notification delivery/suppression receipt(s)",
                $"{importRunCount} local import run state summary/count record(s)",
                $"{crashEventCount} redacted crash diagnostic event(s)"
            ],
            ExcludedInformation:
            [
                "Message bodies and subjects",
                "Raw MIME payloads",
                "OAuth credentials, tokens, and app passwords",
                "Private recipient addresses",
                "Raw unsubscribe URLs and tokens",
                "Personal local filesystem paths",
                "AI prompt content containing mail text"
            ],
            RedactionResultSummary:
                "All free-text fields become [redacted] and identifiers become 16-hex SHA-256 fingerprints before export.",
            AccountProviderScopeSummary: configuredAccountCount == 0
                ? "0 configured provider accounts."
                : $"{configuredAccountCount} configured provider account(s); only SHA-256 fingerprints and protocol flags are included.",
            OperationReferencesSummary:
                $"Includes {auditEventCount} helper audit, {notificationReceiptCount} notification receipt, {importRunCount} import run, and {crashEventCount} crash references.");

    public async Task<DiagnosticsExportDisclosure> CapturePreExportDisclosureAsync(CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var auditEvents = await agentAuditStore.ListAgentAuditEventsAsync(100, cancellationToken);
        var notificationReceipts = notificationReceiptStore is null
            ? []
            : await notificationReceiptStore.ListRecentAsync(250, cancellationToken);
        var importRuns = importRunOutcomeStore is null
            ? []
            : await importRunOutcomeStore.ListAsync(cancellationToken);
        var crashEvents = crashDiagnosticsSink.Snapshot();
        return BuildPreExportDisclosure(
            accounts.Count,
            auditEvents.Count,
            notificationReceipts.Count,
            importRuns.Count,
            crashEvents.Count);
    }

    public static (IReadOnlyList<RedactedThunderbirdDiagnosticEntry> Diagnostics, IReadOnlyList<RedactedThunderbirdRuleReviewEntry> RuleReviews)
        BuildRedactedThunderbirdSupportPayload(
            ThunderbirdMailboxDiscoveryResult? discovery,
            IReadOnlyList<(string RuleName, string RawReason, string DispositionCode)>? ruleReviews)
    {
        var diagnostics = discovery is null
            ? []
            : ThunderbirdDiagnosticRedactor.RedactDiscovery(discovery);
        var reviews = ruleReviews is null || ruleReviews.Count == 0
            ? []
            : ruleReviews
                .Select(static r => ThunderbirdDiagnosticRedactor.RedactRuleReview(r.RuleName, r.RawReason, r.DispositionCode))
                .ToArray();
        return (diagnostics, reviews);
    }

    public Task<DiagnosticsBundleResult> ExportAsync(CancellationToken cancellationToken) =>
        ExportAsync(DefaultBundlePath, cancellationToken);

    public Task<DiagnosticsBundleResult> ExportAsync(
        string path,
        CancellationToken cancellationToken) =>
        ExportWithThunderbirdRedactionAsync(path, null, null, cancellationToken);

    public async Task<DiagnosticsBundleResult> ExportWithThunderbirdRedactionAsync(
        string path,
        ThunderbirdMailboxDiscoveryResult? discovery,
        IReadOnlyList<(string RuleName, string RawReason, string DispositionCode)>? ruleReviews,
        CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var auditEvents = await agentAuditStore.ListAgentAuditEventsAsync(100, cancellationToken);
        var notificationReceipts = notificationReceiptStore is null
            ? []
            : await notificationReceiptStore.ListRecentAsync(250, cancellationToken);
        var importRuns = importRunOutcomeStore is null
            ? []
            : await importRunOutcomeStore.ListAsync(cancellationToken);
        var crashEvents = crashDiagnosticsSink.Snapshot();
        var (tbDiagnostics, tbRuleReviews) = BuildRedactedThunderbirdSupportPayload(discovery, ruleReviews);
        var document = new DiagnosticsBundleDocument(
            CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            ProductionDefaults.CurrentProductVersion,
            ProductionDefaults.CurrentProductInformationalVersion,
            Environment.OSVersion.Platform.ToString(),
            accounts.Select(ToDiagnosticsAccount).ToArray(),
            auditEvents.Select(ToDiagnosticsAuditEvent).ToArray(),
            notificationReceipts.Select(ToDiagnosticsNotificationReceipt).ToArray(),
            importRuns.Select(ToDiagnosticsImportRun).ToArray(),
            crashEvents,
            tbDiagnostics.Count == 0 ? null : tbDiagnostics,
            tbRuleReviews.Count == 0 ? null : tbRuleReviews);

        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
            cancellationToken);

        return new DiagnosticsBundleResult(
            document.Accounts.Count,
            document.CrashDiagnostics.Count,
            document.AgentAudit.Count,
            document.NotificationReceipts.Count,
            path,
            $"Exported redacted support bundle for {document.Accounts.Count} account(s), {document.CrashDiagnostics.Count} crash event(s), {document.AgentAudit.Count} helper event(s), and {document.NotificationReceipts.Count} notification receipt(s).");
    }

    private static DiagnosticsAccount ToDiagnosticsAccount(StoredImapSmtpAccount account) =>
        new(
            AccountFingerprint: Fingerprint($"{account.AccountId}|{account.ProviderProfileId}|{account.EmailAddress}"),
            DisplayName: RedactFreeText(account.DisplayName),
            ProviderProfileId: RedactFreeText(account.ProviderProfileId),
            IncomingHost: RedactFreeText(account.ImapHost),
            IncomingPort: account.ImapPort,
            IncomingSecurity: account.ImapSecurity.ToString(),
            OutgoingHost: RedactFreeText(account.SmtpHost),
            OutgoingPort: account.SmtpPort,
            OutgoingSecurity: account.SmtpSecurity.ToString(),
            Health: account.Health is null ? null : ToDiagnosticsHealth(account.Health),
            SyncTimeline: (account.SyncHealthTimeline ?? [])
                .Select(ToDiagnosticsTimelineEntry)
                .ToArray());

    private static DiagnosticsSyncHealth ToDiagnosticsHealth(SyncHealth health) =>
        new(
            health.State,
            health.LastSuccessfulSync,
            health.LastAttemptAt,
            health.NextRetryAt,
            RedactFreeText(health.UserAction),
            RedactFreeText(health.LastError),
            RedactFreeText(health.RetryStatus),
            health.ConsecutiveFailureCount);

    private static DiagnosticsSyncTimelineEntry ToDiagnosticsTimelineEntry(SyncHealthTimelineEntry entry) =>
        new(
            entry.OccurredAt,
            entry.State,
            RedactFreeText(entry.Summary),
            RedactFreeText(entry.UserAction),
            entry.NextRetryAt,
            RedactFreeText(entry.RetryStatus));

    private static DiagnosticsAuditEvent ToDiagnosticsAuditEvent(AgentAuditEvent auditEvent) =>
        new(
            auditEvent.Timestamp,
            Fingerprint(auditEvent.ClientId),
            RedactFreeText(auditEvent.ClientDisplayName),
            RedactFreeText(auditEvent.Surface),
            RedactFreeText(auditEvent.Action),
            RedactFreeText(auditEvent.Outcome),
            RedactAuditDetail(auditEvent.Detail));

    private static DiagnosticsNotificationReceipt ToDiagnosticsNotificationReceipt(NotificationReceipt receipt) =>
        new(
            receipt.OccurredAtUtc,
            Fingerprint(receipt.EventFingerprint),
            receipt.Category,
            receipt.Status,
            receipt.ReasonCode,
            receipt.ReasonCode.ToString(),
            NotificationPreferenceService.NormalizePrivacyMode(receipt.PrivacyMode),
            NormalizeDiagnosticsRoute(receipt.Route),
            receipt.AuthorizationStatus,
            receipt.IsUserInitiated);

    private static DiagnosticsImportRun ToDiagnosticsImportRun(ImportRunOutcomeState run) =>
        new(
            Fingerprint(run.RunFingerprint),
            run.Kind,
            run.Outcome,
            run.ImportedCount,
            run.SkippedCount,
            run.ReviewCount,
            run.IsPending,
            run.IsDelivered,
            run.StartedAtUtc,
            run.UpdatedAtUtc);

    private static string RedactFreeText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : "[redacted]";

    private static string RedactAuditDetail(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : "Detail redacted for diagnostics bundle.";

    private static string NormalizeDiagnosticsRoute(string? route) =>
        route?.Trim().ToLowerInvariant() switch
        {
            "calendar" => "calendar",
            "mail" => "mail",
            "tasks" => "tasks",
            "accounts" => "accounts",
            "outbox" => "outbox",
            "clean" => "clean",
            "settings" => "settings",
            _ => "app"
        };

    private static string Fingerprint(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "unavailable";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}

public sealed record DiagnosticsExportDisclosure(
    IReadOnlyList<string> IncludedInformation,
    IReadOnlyList<string> ExcludedInformation,
    string RedactionResultSummary,
    string AccountProviderScopeSummary,
    string OperationReferencesSummary);
