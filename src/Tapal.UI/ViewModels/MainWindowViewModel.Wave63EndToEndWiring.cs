// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Contacts;
using Tapal.Core.Subscriptions;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal async Task<ContactAccountHistoryResult> LoadAccountScopedContactHistoryAsync(
        ContactCardIdentityScope contactCard,
        IReadOnlyList<ContactCardIdentityScope>? mergedCards,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contactCard);
        if (localStore is SqliteLocalMailStore sqliteStore)
        {
            return await sqliteStore.ListContactAccountMessageHistoryAsync(
                contactCard,
                mergedCards,
                cancellationToken);
        }

        return ContactMessageHistoryService.ResolveMergedSurvivorHistory(
            contactCard,
            mergedCards ?? [],
            []);
    }

    internal SubscriptionCombinedPreviewSnapshot BuildSelectedSubscriptionCombinedPreview(
        string cohortId,
        SubscriptionFutureActionKind futureChoice,
        SubscriptionCurrentMailActionKind currentChoice,
        MailUnsubscribeLadderLevel ladderLevel,
        IReadOnlyList<SubscriptionCohortMessageRef> messages) =>
        MailSubscriptionCombinedActionCoordinator.BuildFrozenPreview(
            cohortId,
            futureChoice,
            currentChoice,
            ladderLevel,
            messages);

    internal bool RequiresSelectedSubscriptionPreviewRefresh(
        SubscriptionCombinedPreviewSnapshot frozen,
        IReadOnlyList<SubscriptionCohortMessageRef> latest) =>
        MailSubscriptionCombinedActionCoordinator.RequiresRefreshForMembershipDrift(frozen, latest);

    internal SubscriptionChunkedExecutionPlan PlanSelectedSubscriptionLargeCohort(
        string cohortId,
        IReadOnlyList<SubscriptionCohortMessageRef> messages,
        SubscriptionCurrentMailActionKind actions,
        int maxChunkRows = MailSubscriptionCombinedActionCoordinator.MaximumChunkRows,
        int maxChunkEncodedBytes = MailSubscriptionCombinedActionCoordinator.MaximumChunkEncodedBytes) =>
        MailSubscriptionCombinedActionCoordinator.PlanChunkedLargeCohort(
            cohortId,
            messages,
            actions,
            maxChunkRows,
            maxChunkEncodedBytes);

    internal Task<SubscriptionPredecessorVerdict> EvaluateSelectedSubscriptionPredecessorAsync(
        string cohortId,
        string batchId,
        int memberOrdinal,
        string moveOperationId,
        string requiredReadOperationId,
        CancellationToken cancellationToken)
    {
        if (localStore is SqliteLocalMailStore sqliteStore)
        {
            return sqliteStore.EvaluateSubscriptionOperationPredecessorAsync(
                cohortId,
                batchId,
                memberOrdinal,
                moveOperationId,
                requiredReadOperationId,
                cancellationToken);
        }

        return Task.FromResult(new SubscriptionPredecessorVerdict(
            Admitted: false,
            RefusalReason: "SQLite mail store is required for combined-queue predecessor custody."));
    }
}
