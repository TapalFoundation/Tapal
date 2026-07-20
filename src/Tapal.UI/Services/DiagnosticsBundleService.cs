using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;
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
    IReadOnlyList<SanitizedCrashDiagnostic> CrashDiagnostics);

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
        ImportRunOutcomeStore? importRunOutcomeStore = null)
    {
        this.configurationStore = configurationStore;
        this.agentAuditStore = agentAuditStore;
        this.crashDiagnosticsSink = crashDiagnosticsSink;
        this.notificationReceiptStore = notificationReceiptStore;
        this.importRunOutcomeStore = importRunOutcomeStore;
        DefaultBundlePath = Path.Combine(
            platformServices.Paths.LogsDirectory,
            "tapal-diagnostics-bundle.json");
    }

    public string DefaultBundlePath { get; }

    public Task<DiagnosticsBundleResult> ExportAsync(CancellationToken cancellationToken) =>
        ExportAsync(DefaultBundlePath, cancellationToken);

    public async Task<DiagnosticsBundleResult> ExportAsync(
        string path,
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
        var document = new DiagnosticsBundleDocument(
            CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            ProductionDefaults.ProductVersion,
            ProductionDefaults.ProductInformationalVersion,
            Environment.OSVersion.Platform.ToString(),
            accounts.Select(ToDiagnosticsAccount).ToArray(),
            auditEvents.Select(ToDiagnosticsAuditEvent).ToArray(),
            notificationReceipts.Select(ToDiagnosticsNotificationReceipt).ToArray(),
            importRuns.Select(ToDiagnosticsImportRun).ToArray(),
            crashEvents);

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
            DisplayName: Sanitize(account.DisplayName),
            ProviderProfileId: Sanitize(account.ProviderProfileId),
            IncomingHost: Sanitize(account.ImapHost),
            IncomingPort: account.ImapPort,
            IncomingSecurity: account.ImapSecurity.ToString(),
            OutgoingHost: Sanitize(account.SmtpHost),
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
            Sanitize(health.UserAction),
            Sanitize(health.LastError),
            Sanitize(health.RetryStatus),
            health.ConsecutiveFailureCount);

    private static DiagnosticsSyncTimelineEntry ToDiagnosticsTimelineEntry(SyncHealthTimelineEntry entry) =>
        new(
            entry.OccurredAt,
            entry.State,
            Sanitize(entry.Summary),
            Sanitize(entry.UserAction),
            entry.NextRetryAt,
            Sanitize(entry.RetryStatus));

    private static DiagnosticsAuditEvent ToDiagnosticsAuditEvent(AgentAuditEvent auditEvent) =>
        new(
            auditEvent.Timestamp,
            Fingerprint(auditEvent.ClientId),
            Sanitize(auditEvent.ClientDisplayName),
            Sanitize(auditEvent.Surface),
            Sanitize(auditEvent.Action),
            Sanitize(auditEvent.Outcome),
            RedactAuditDetail(auditEvent.Detail));

    private static DiagnosticsNotificationReceipt ToDiagnosticsNotificationReceipt(NotificationReceipt receipt) =>
        new(
            receipt.OccurredAtUtc,
            receipt.EventFingerprint,
            receipt.Category,
            receipt.Status,
            receipt.ReasonCode,
            receipt.Reason,
            receipt.PrivacyMode,
            receipt.Route,
            receipt.AuthorizationStatus,
            receipt.IsUserInitiated);

    private static DiagnosticsImportRun ToDiagnosticsImportRun(ImportRunOutcomeState run) =>
        new(
            run.RunFingerprint,
            run.Kind,
            run.Outcome,
            run.ImportedCount,
            run.SkippedCount,
            run.ReviewCount,
            run.IsPending,
            run.IsDelivered,
            run.StartedAtUtc,
            run.UpdatedAtUtc);

    private static string Sanitize(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : RedactMailContent(CrashDiagnosticsSanitizer.SanitizeText(value));

    private static string RedactAuditDetail(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : "Detail redacted for diagnostics bundle.";

    private static string RedactMailContent(string value) =>
        Regex.Replace(
            value,
            @"\b(subject|body|snippet|preview|raw mime|raw_mime)\s*[:=]?\s*[^.;|]*",
            "$1 [redacted]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
