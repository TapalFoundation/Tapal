// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum WorkflowDomainKind
{
    Setup = 0,
    ProviderHealth = 1,
    SyncIndex = 2,
    MailSearch = 3,
    ComposerQueue = 4,
    Reminders = 5,
    Notifications = 6,
    Cleanup = 7,
    SupportExport = 8,
    AiApproval = 9,
    PimWriteback = 10
}

public sealed record WorkflowTypedStateSnapshot(
    WorkflowDomainKind Domain,
    string StateTag,
    string Summary,
    bool IsBlocking,
    bool CanRecoverSafely,
    long Generation);

public sealed record WorkflowTypedStateOverview(
    IReadOnlyList<WorkflowTypedStateSnapshot> Domains,
    int BlockingCount,
    int RecoverableCount);
