// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long workflowTypedStateGeneration;

    public WorkflowTypedStateOverview GetWorkflowTypedStateOverview()
    {
        var gen = Interlocked.Increment(ref workflowTypedStateGeneration);
        var hasAccounts = HasRealAccounts;
        var isOnboarding = IsFirstRunOnboardingActive;
        var hasPendingUndoSend = UndoSendItems.Count > 0;
        var isScanningCleanup = IsCleaningAssistantScanRunning;

        IReadOnlyList<WorkflowTypedStateSnapshot> domains =
        [
            new(WorkflowDomainKind.Setup, isOnboarding ? "Onboarding" : "Complete", isOnboarding ? "First-run setup active" : "Workspace setup completed", false, true, gen),
            new(WorkflowDomainKind.ProviderHealth, hasAccounts ? "Configured" : "NoAccount", hasAccounts ? "Provider bindings registered" : "Add an account to sync providers", false, true, gen),
            new(WorkflowDomainKind.SyncIndex, "Tracked", "Local SQLCipher index active", false, true, gen),
            new(WorkflowDomainKind.MailSearch, string.IsNullOrEmpty(SearchText) ? "Unfiltered" : "Filtered", string.IsNullOrEmpty(SearchText) ? "Full mailbox scope" : "Search filter active", false, true, gen),
            new(WorkflowDomainKind.ComposerQueue, hasPendingUndoSend ? "HoldWindow" : (Composer.HasAttachments ? "DraftReady" : "Idle"), hasPendingUndoSend ? "Undo Send hold timer active" : "Composer queue ready", false, true, gen),
            new(WorkflowDomainKind.Reminders, "Tracked", "Reminder scheduler isolated on local store", false, true, gen),
            new(WorkflowDomainKind.Notifications, "PolicyBound", "Privacy/focus rules govern notification dispatch", false, true, gen),
            new(WorkflowDomainKind.Cleanup, isScanningCleanup ? "Scanning" : "Ready", string.IsNullOrWhiteSpace(CleaningAssistantSummary) ? "Cleaning workspace ready" : CleaningAssistantSummary, false, true, gen),
            new(WorkflowDomainKind.SupportExport, "RedactedOnly", "Support diagnostics require explicit user export", false, true, gen),
            new(WorkflowDomainKind.AiApproval, "OptInGated", "AI transformations require explicit user approval", false, true, gen),
            new(WorkflowDomainKind.PimWriteback, "ReviewedOnly", "Calendar and contact mutations require reviewed writeback", false, true, gen)
        ];

        return new WorkflowTypedStateOverview(
            domains,
            BlockingCount: domains.Count(d => d.IsBlocking),
            RecoverableCount: domains.Count(d => d.CanRecoverSafely));
    }
}
