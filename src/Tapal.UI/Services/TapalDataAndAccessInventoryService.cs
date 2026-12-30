// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using Tapal.Core.Contracts;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

/// <summary>
/// Canonical plan section 12.4 searchable local data-and-access inventory input context.
/// </summary>
public sealed record DataAndAccessInventoryContext(
    bool BlockRemoteContent,
    bool RequireAttachmentConfirmation,
    bool IsLocalAiEnabled,
    bool IsLocalEmbeddingsEnabled,
    bool AllowCloudAi,
    bool HasLegacyModelMetadata,
    string NotificationModeSummary,
    int PendingScheduledSendCount,
    int HelperAuditEventCount,
    int ImportRunCount,
    int CrashDiagnosticCount,
    DateTimeOffset? LastDiagnosticsExportUtc = null);

/// <summary>
/// Single searchable item in Tapal's local data-and-access inventory (section 12.4).
/// </summary>
public sealed record DataAndAccessInventoryEntry(
    string Id,
    string Category,
    string Title,
    string Purpose,
    string ScopeAndLocation,
    string LastUseSummary,
    string CurrentStatus,
    string RevokeOrDisableConsequence,
    string DeleteLocalDataConsequence,
    string ReEnablePath,
    bool IsOptionalDiagnostic = false,
    bool IsEnabledByDefault = false);

/// <summary>
/// Complete section 12.4 snapshot paired with section 12.5 pre-export disclosure.
/// </summary>
public sealed record DataAndAccessInventorySnapshot(
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<DataAndAccessInventoryEntry> Entries,
    bool OptionalDiagnosticsEnabledByDefault,
    bool OptionalDiagnosticsRequiredForNormalUse,
    DiagnosticsExportDisclosure SupportExportDisclosure);

/// <summary>
/// Produces a searchable, secret-free, path-free inventory of local data holdings, provider grants,
/// OS permissions, notification delivery modes, scheduled sends, imports, AI boundaries, helpers,
/// and support exports.
/// </summary>
public sealed class TapalDataAndAccessInventoryService
{
    private readonly AccountConfigurationStore? configurationStore;
    private readonly NotificationPreferenceService? notificationPreferenceService;
    private readonly IAgentAuditStore? agentAuditStore;
    private readonly ImportRunOutcomeStore? importRunOutcomeStore;
    private readonly DiagnosticsBundleService? diagnosticsBundleService;

    public TapalDataAndAccessInventoryService(
        AccountConfigurationStore? configurationStore = null,
        NotificationPreferenceService? notificationPreferenceService = null,
        IAgentAuditStore? agentAuditStore = null,
        ImportRunOutcomeStore? importRunOutcomeStore = null,
        DiagnosticsBundleService? diagnosticsBundleService = null)
    {
        this.configurationStore = configurationStore;
        this.notificationPreferenceService = notificationPreferenceService;
        this.agentAuditStore = agentAuditStore;
        this.importRunOutcomeStore = importRunOutcomeStore;
        this.diagnosticsBundleService = diagnosticsBundleService;
    }

    public async Task<DataAndAccessInventorySnapshot> CaptureAsync(
        DataAndAccessInventoryContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<StoredImapSmtpAccount> accounts = configurationStore is null
            ? Array.Empty<StoredImapSmtpAccount>()
            : await configurationStore.ListAsync(cancellationToken).ConfigureAwait(false);

        NotificationPreferences? notificationPrefs = null;
        if (notificationPreferenceService is not null)
        {
            notificationPrefs = await notificationPreferenceService.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<AgentAuditEvent> audits = agentAuditStore is null
            ? Array.Empty<AgentAuditEvent>()
            : await agentAuditStore.ListAgentAuditEventsAsync(100, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<ImportRunOutcomeState> importRuns = importRunOutcomeStore is null
            ? Array.Empty<ImportRunOutcomeState>()
            : await importRunOutcomeStore.ListAsync(cancellationToken).ConfigureAwait(false);

        var disclosure = diagnosticsBundleService is not null
            ? await diagnosticsBundleService.CapturePreExportDisclosureAsync(cancellationToken).ConfigureAwait(false)
            : BuildFallbackDisclosure(accounts.Count, audits.Count, importRuns.Count, context.CrashDiagnosticCount);

        return BuildSnapshot(context, accounts, notificationPrefs, audits, importRuns, disclosure);
    }

    public static DataAndAccessInventorySnapshot BuildSnapshot(
        DataAndAccessInventoryContext context,
        IReadOnlyList<StoredImapSmtpAccount>? accounts = null,
        NotificationPreferences? notificationPreferences = null,
        IReadOnlyList<AgentAuditEvent>? auditEvents = null,
        IReadOnlyList<ImportRunOutcomeState>? importRuns = null,
        DiagnosticsExportDisclosure? supportExportDisclosure = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var accountList = accounts ?? Array.Empty<StoredImapSmtpAccount>();
        var auditList = auditEvents ?? Array.Empty<AgentAuditEvent>();
        var importList = importRuns ?? Array.Empty<ImportRunOutcomeState>();
        var disclosure = supportExportDisclosure ??
            BuildFallbackDisclosure(accountList.Count, auditList.Count, importList.Count, context.CrashDiagnosticCount);

        var latestSync = accountList
            .Select(a => a.Health?.LastSuccessfulSync)
            .Where(t => t.HasValue)
            .OrderByDescending(t => t!.Value)
            .FirstOrDefault();

        var latestAudit = auditList
            .OrderByDescending(a => a.Timestamp)
            .Select(a => a.Timestamp)
            .FirstOrDefault();

        var latestImport = importList
            .OrderByDescending(r => r.UpdatedAtUtc)
            .Select(r => r.UpdatedAtUtc)
            .FirstOrDefault();

        var effectiveNotifMode = string.IsNullOrWhiteSpace(context.NotificationModeSummary)
            ? (notificationPreferences is null
                ? "Direct device (local polling; no Tapal push server)"
                : $"Direct device · Privacy: {notificationPreferences.PrivacyMode} · Badge: {notificationPreferences.BadgeMode}")
            : context.NotificationModeSummary;

        var providerKinds = accountList
            .Select(a => a.ProviderProfileId)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var providerScopeLabel = providerKinds.Length == 0
            ? "No active provider credentials stored"
            : string.Join(", ", providerKinds);

        var entries = new List<DataAndAccessInventoryEntry>(9)
        {
            new(
                Id: "provider-oauth-credentials",
                Category: "Provider OAuth Grants & App Passwords",
                Title: accountList.Count == 0
                    ? "No provider grants or app passwords configured"
                    : $"{accountList.Count.ToString(CultureInfo.InvariantCulture)} direct provider connection(s) ({providerScopeLabel})",
                Purpose: "Authenticate directly with user-chosen Gmail, Microsoft, or IMAP/SMTP servers with no Tapal middleman.",
                ScopeAndLocation: "Device-local encrypted account catalog (accounts.json) + OS Keychain / SecretStore.",
                LastUseSummary: latestSync.HasValue
                    ? $"Last verified sync: {latestSync.Value.ToUniversalTime():u}"
                    : "No provider sync timestamp recorded yet.",
                CurrentStatus: accountList.Count == 0
                    ? "No active OAuth grants or app passwords."
                    : $"{accountList.Count.ToString(CultureInfo.InvariantCulture)} account(s) enrolled with scoped direct-provider secrets.",
                RevokeOrDisableConsequence: "Pauses or disables provider mail/calendar/contact sync for that account while keeping already-downloaded local mail readable.",
                DeleteLocalDataConsequence: "Removing an account deletes local tokens/passwords and removes locally cached account records from this device without altering remote server mail.",
                ReEnablePath: "Settings -> Accounts -> Add or Reconnect Account to grant OAuth scopes or enter an app password again."),

            new(
                Id: "os-permissions-surface",
                Category: "OS Permissions",
                Title: "Contacts, Calendar, Notifications, Files, Background, Camera/Microphone",
                Purpose: "Gate optional operating-system dialogs, user-chosen file import/save pickers, local alerts, and mail/calendar views.",
                ScopeAndLocation: "OS-managed per-app privacy grants; Tapal stores no advertising ID or cross-app profile.",
                LastUseSummary: "Evaluated on demand per user-initiated action (no hidden background collection).",
                CurrentStatus: $"Remote images blocked: {context.BlockRemoteContent}; Attachment prompt: {context.RequireAttachmentConfirmation}.",
                RevokeOrDisableConsequence: "Revoking Notifications or Files pauses OS banners or automatic file access while keeping core local mail reading usable.",
                DeleteLocalDataConsequence: "Removing local preferences resets confirmation prompts to ask-first defaults without deleting remote mail.",
                ReEnablePath: "OS System Settings -> Privacy & Security (Notifications / Files) or Tapal Settings -> Privacy."),

            new(
                Id: "notification-mode-ownership",
                Category: "Notification Mode & Provider Dependency",
                Title: "Local-first Direct Device notification evaluation",
                Purpose: "Evaluate local reminders and new-mail rules on this device without forwarding mailbox tokens or mail to a Tapal push service.",
                ScopeAndLocation: "Device-local encrypted policy store (notifications.json) and redacted receipt store (notification-receipts.json).",
                LastUseSummary: "Evaluated during user-enabled foreground/scheduled sync cycles.",
                CurrentStatus: effectiveNotifMode,
                RevokeOrDisableConsequence: "Switching Focus/Quiet Hours or disabling banners suppresses OS alerts while preserving in-app unread counts.",
                DeleteLocalDataConsequence: "Clearing receipt history removes local delivery logs without affecting provider delivery or mail state.",
                ReEnablePath: "Settings -> Notifications -> adjust badge, privacy, focus, or quiet-hours rules."),

            new(
                Id: "scheduled-send-ownership",
                Category: "Scheduled-Send Ownership",
                Title: context.PendingScheduledSendCount == 0
                    ? "Local outbox queue (0 queued scheduled sends)"
                    : $"Local outbox queue ({context.PendingScheduledSendCount.ToString(CultureInfo.InvariantCulture)} queued operation(s))",
                Purpose: "Hold Undo Send and explicit Send Later operations in the encrypted client outbox until the scheduled UTC window opens.",
                ScopeAndLocation: "Device-local encrypted SQLite mail database (queued operations table); requires open/running client unless provider-native is chosen.",
                LastUseSummary: context.PendingScheduledSendCount == 0
                    ? "No queued scheduled sends waiting."
                    : $"{context.PendingScheduledSendCount.ToString(CultureInfo.InvariantCulture)} queued send/operation waiting on this device.",
                CurrentStatus: "Client-owned encrypted local queue (never transmitted before scheduled deadline or user Cancel).",
                RevokeOrDisableConsequence: "Cancelling a queued send returns the message to local draft editing before provider submission.",
                DeleteLocalDataConsequence: "Deleting a draft or removing an account cancels queued unsent operations before transmission.",
                ReEnablePath: "Composer -> Send Later to queue a new reviewed scheduled send."),

            new(
                Id: "imports-and-transfers",
                Category: "Imports & Device Transfers",
                Title: $"Local EML, MBOX, vCard, Apple Mail & Thunderbird imports ({Math.Max(context.ImportRunCount, importList.Count).ToString(CultureInfo.InvariantCulture)} run(s))",
                Purpose: "Import user-selected mailboxes/contacts read-only into local storage without mutating the source application or remote servers.",
                ScopeAndLocation: "Device-local encrypted SQLite database and redacted outcome ledger (import-runs.json); user-picked source paths are never exported.",
                LastUseSummary: latestImport != default
                    ? $"Last import activity: {latestImport.ToUniversalTime():u}"
                    : "No local import sessions recorded.",
                CurrentStatus: $"{Math.Max(context.ImportRunCount, importList.Count).ToString(CultureInfo.InvariantCulture)} tracked local import session(s); source folders remain untouched.",
                RevokeOrDisableConsequence: "Cancelling or skipping an import stops reading new items cleanly while retaining rollback checkpoints for imported local batches.",
                DeleteLocalDataConsequence: "Rolling back an import run removes only the locally imported messages owned by that run without changing source files.",
                ReEnablePath: "Settings -> Support -> Choose EML / MBOX / Profile Folder to start a reviewed read-only import."),

            new(
                Id: "private-server-processors",
                Category: "Private Server Processors & Data Retention",
                Title: "Optional Private Tapal Gateway (disabled by default)",
                Purpose: "Optional opt-in server-mediated AI transforms with System-1 PII redaction and zero silent mail egress.",
                ScopeAndLocation: "External Tapal Gateway only when explicitly configured and toggled per request; zero automatic background uploads.",
                LastUseSummary: "Cloud AI is off/unavailable in this baseline configuration.",
                CurrentStatus: context.AllowCloudAi
                    ? "Gateway opt-in allowed only on explicit reviewed requests."
                    : "Cloud assistance disabled; mail connects directly to user-chosen mail providers only.",
                RevokeOrDisableConsequence: "Disabling gateway requests stops any server AI calls immediately while keeping all mail, search, cleanup, and local features working.",
                DeleteLocalDataConsequence: "No server-retained mailbox archive is maintained by the client; revoking tokens ends gateway access.",
                ReEnablePath: "Composer Writing Tools -> explicit Private Gateway toggle when a reviewed gateway endpoint is configured."),

            new(
                Id: "os-model-and-legacy-metadata",
                Category: "OS Model Capability & Legacy Metadata",
                Title: "Local AI capability & retired model-registry boundary",
                Purpose: "Expose opt-in local Writing Tools / meaning search without bundling model weights or running an App-owned LLM runtime.",
                ScopeAndLocation: "Device-local encrypted privacy choices & legacy model metadata registry (local-models.json kept read-only/unexecuted).",
                LastUseSummary: context.IsLocalAiEnabled || context.IsLocalEmbeddingsEnabled
                    ? "Local deterministic/embedding options enabled by explicit opt-in."
                    : "Local AI features disabled by user default.",
                CurrentStatus: $"Local suggestions: {context.IsLocalAiEnabled}; Local meaning index: {context.IsLocalEmbeddingsEnabled}; Legacy model import retired: true; Unresolved legacy metadata: {context.HasLegacyModelMetadata}.",
                RevokeOrDisableConsequence: "Turning off Local Assistant or Meaning Search halts optional local enrichment while preserving mail, rules, cleanup, and deterministic search.",
                DeleteLocalDataConsequence: "Resetting Privacy restores defaults and clears local preferences without modifying user mailbox data.",
                ReEnablePath: "Settings -> Privacy -> toggle Enable local-only Assistant suggestions or Allow private meaning search on this device."),

            new(
                Id: "helpers-and-integrations",
                Category: "Helpers & External Integrations",
                Title: $"Local MCP Helpers & External Links ({Math.Max(context.HelperAuditEventCount, auditList.Count).ToString(CultureInfo.InvariantCulture)} audited event(s))",
                Purpose: "Provide opt-in, scoped, revocable loopback helper access and explicit external browser confirmation.",
                ScopeAndLocation: "Device-local loopback host (127.0.0.1) + encrypted audit log & device-local external-link preferences; no third-party telemetry.",
                LastUseSummary: latestAudit != default
                    ? $"Last helper audit entry: {latestAudit.ToUniversalTime():u}"
                    : "No helper access events recorded.",
                CurrentStatus: $"{Math.Max(context.HelperAuditEventCount, auditList.Count).ToString(CultureInfo.InvariantCulture)} audited helper event(s); link opening obeys user confirmation.",
                RevokeOrDisableConsequence: "Revoking helper passes immediately refuses helper requests with fail-closed session/token checks.",
                DeleteLocalDataConsequence: "Revoking passes and resetting External Link preferences restores safe ask-first defaults without altering mail.",
                ReEnablePath: "Settings -> Helpers -> create a new scoped pass when needed."),

            new(
                Id: "support-diagnostics-exports",
                Category: "Support & Diagnostics Exports",
                Title: "Redacted support bundle & crash sink (off by default, optional)",
                Purpose: "Allow user-triggered local diagnostic export strictly free of mail bodies, subjects, raw MIME, credentials, tokens, or personal paths.",
                ScopeAndLocation: "Device-local logs directory (tapal-diagnostics-bundle.json); never auto-uploaded and unnecessary for normal mail use.",
                LastUseSummary: context.LastDiagnosticsExportUtc.HasValue
                    ? $"Last explicit export: {context.LastDiagnosticsExportUtc.Value.ToUniversalTime():u}"
                    : "No support bundle exported in this session (disabled by default).",
                CurrentStatus: $"Optional diagnostics off by default; crash events captured in-memory: {context.CrashDiagnosticCount.ToString(CultureInfo.InvariantCulture)}; pre-export inspection active.",
                RevokeOrDisableConsequence: "Not exporting keeps zero diagnostic bundles on disk with zero impact on mail, cleanup, sync, or search.",
                DeleteLocalDataConsequence: "Deleting an exported tapal-diagnostics-bundle.json file removes that local support artifact cleanly.",
                ReEnablePath: "Settings -> Support -> inspect disclosure and click Export Bundle when assistance is needed.",
                IsOptionalDiagnostic: true,
                IsEnabledByDefault: false)
        };

        return new DataAndAccessInventorySnapshot(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Entries: entries.AsReadOnly(),
            OptionalDiagnosticsEnabledByDefault: false,
            OptionalDiagnosticsRequiredForNormalUse: false,
            SupportExportDisclosure: disclosure);
    }

    public static IReadOnlyList<DataAndAccessInventoryEntry> Filter(
        IReadOnlyList<DataAndAccessInventoryEntry> entries,
        string? query)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (string.IsNullOrWhiteSpace(query))
        {
            return entries;
        }

        var term = query.Trim();
        return entries
            .Where(entry =>
                entry.Category.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.Purpose.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.ScopeAndLocation.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.CurrentStatus.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.RevokeOrDisableConsequence.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.DeleteLocalDataConsequence.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                entry.ReEnablePath.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static DiagnosticsExportDisclosure BuildFallbackDisclosure(
        int accountCount,
        int auditCount,
        int importCount,
        int crashCount) =>
        new(
            IncludedInformation:
            [
                $"{accountCount} configured account fingerprint(s), security mode, and redacted sync health/timeline counts",
                $"{auditCount} helper audit event(s) with SHA-256 client fingerprints and redacted detail notices",
                $"{importCount} local import run state summary/count record(s)",
                $"{crashCount} redacted crash diagnostic event(s)"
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
            AccountProviderScopeSummary: accountCount == 0
                ? "0 configured provider accounts."
                : $"{accountCount} configured provider account(s); only SHA-256 fingerprints and protocol flags are included.",
            OperationReferencesSummary:
                $"Includes {auditCount} helper audit, {importCount} import run, and {crashCount} crash references.");
}
