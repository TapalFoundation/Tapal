// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Productivity;
using Innvt.Framework.Core.Productivity;

namespace Tapal.App.Services;

/// <summary>
/// Tapal host over Wave 12I <see cref="ProductivityWorkflowCoordinator"/> (<c>C1171</c>),
/// binding Global To-do and Journal paged reads to query epochs and enforcing conditional
/// incarnation/revision checks with explicit <see cref="ProductivityMutationDisposition.UnknownEffect"/> custody.
/// </summary>
public sealed class TapalProductivityWorkflowService
{
    public int MaxPageSize => ProductivityWorkflowCoordinator.DefaultMaxPageSize;

    public bool TryValidateTaskReadWindow(
        ProductivityWindowResult<PortableTaskItemSnapshot>? result,
        string? expectedQueryEpoch,
        out string? refusalReason,
        int maxPageSize = ProductivityWorkflowCoordinator.DefaultMaxPageSize) =>
        ProductivityWorkflowCoordinator.TryValidateReadWindow(
            result,
            expectedQueryEpoch,
            out refusalReason,
            maxPageSize);

    public bool TryValidateJournalReadWindow(
        ProductivityWindowResult<PortableJournalEntrySnapshot>? result,
        string? expectedQueryEpoch,
        out string? refusalReason,
        int maxPageSize = ProductivityWorkflowCoordinator.DefaultMaxPageSize) =>
        ProductivityWorkflowCoordinator.TryValidateReadWindow(
            result,
            expectedQueryEpoch,
            out refusalReason,
            maxPageSize);

    public ProductivityMutationOutcome<PortableTaskItemSnapshot> EvaluateConditionalTaskMutation(
        ProductivityRecordIdentity? expectedIdentity,
        ProductivityRecordIdentity? currentStoreIdentity,
        ProductivityMutationDisposition reportedDisposition,
        PortableTaskItemSnapshot? updatedSnapshot)
    {
        if (updatedSnapshot is not null)
        {
            updatedSnapshot.Validate();
        }

        return ProductivityWorkflowCoordinator.EvaluateConditionalMutation(
            expectedIdentity,
            currentStoreIdentity,
            reportedDisposition,
            updatedSnapshot);
    }

    public ProductivityMutationOutcome<PortableJournalEntrySnapshot> EvaluateConditionalJournalMutation(
        ProductivityRecordIdentity? expectedIdentity,
        ProductivityRecordIdentity? currentStoreIdentity,
        ProductivityMutationDisposition reportedDisposition,
        PortableJournalEntrySnapshot? updatedSnapshot)
    {
        if (updatedSnapshot is not null)
        {
            updatedSnapshot.Validate();
        }

        return ProductivityWorkflowCoordinator.EvaluateConditionalMutation(
            expectedIdentity,
            currentStoreIdentity,
            reportedDisposition,
            updatedSnapshot);
    }
}
