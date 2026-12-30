// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // An automatic/nested original load is a real App operation, but is not a
    // user submission in the shared editor session. A fresh session must remain
    // able to inertly Resume before it admits a user action.
    private sealed class MailRulesEditorOriginalLoad(long generation, CancellationToken cancellationToken,
        long consumedEditorThroughRevision, bool preserveConsumedOnFailure, MailRulesEditorOriginalAction? parent)
    {
        internal readonly MailRulesEditorOriginalAction? OriginalParent = parent;
        internal readonly long Generation = generation, ConsumedEditorThroughRevision = consumedEditorThroughRevision;
        internal readonly CancellationToken OriginalCancellation = cancellationToken;
        internal readonly bool PreserveConsumedOnFailure = preserveConsumedOnFailure;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task? ActualFullTask;
        internal Task<MailRuleMutationSnapshot?>? ActualReadTask;
        internal Task<MailRuleMutationSnapshot?>? FirstConflictingReadTask;
        internal MailRuleMutationSnapshot? ActualReturnedSnapshot;
        internal bool ReadInvocationEntered, ReadInvocationReturned, ReadReturnObserved, FullReturnObserved;
        internal Exception? ReadInvocationFailure, ReadTaskFailure, BodyOrProjectionFailure, BookkeepingFailure;

        internal void RetainOriginalReadTask(Task<MailRuleMutationSnapshot?> actual)
        {
            ArgumentNullException.ThrowIfNull(actual);
            if (ActualReadTask is null) ActualReadTask = actual;
            else if (!ReferenceEquals(ActualReadTask, actual))
            {
                FirstConflictingReadTask ??= actual;
                var error = new InvalidOperationException("Keep both original Rules load Tasks; never replace the first.");
                BookkeepingFailure ??= error;
                throw error;
            }
        }

        internal void ObserveOriginalReadReturn(MailRuleMutationSnapshot? actual)
        {
            if (ActualReadTask is null || ReadReturnObserved)
            {
                var error = new InvalidOperationException("Retain the actual original Rules read return once before projection.");
                BookkeepingFailure ??= error;
                throw error;
            }
            ActualReturnedSnapshot = actual; ReadReturnObserved = true; // null is a genuine missing return
        }

        internal bool AllReachedManagedTasksSettled => ActualFullTask is { IsCompleted: true } &&
            ActualReadTask is not { IsCompleted: false } && FirstConflictingReadTask is not { IsCompleted: false } &&
            Settlement.ActualActivationTask is not { IsCompleted: false } &&
            Settlement.ActualProducerTask is not { IsCompleted: false } &&
            Settlement.ActualDrainTask is not { IsCompleted: false } &&
            // A reached invocation with no returned lower Task is unresolved,
            // even when the original core handles its exception and returns.
            // Reserve itself may have entered ownership before throwing.
            (!ReadInvocationEntered || ReadInvocationReturned && ActualReadTask is { IsCompleted: true } &&
                (Settlement.ManagedWriterRetirementConfirmed || Settlement.KnownOrdinaryUnbound));
    }

    private readonly List<MailRulesEditorOriginalLoad> mailRulesEditorOriginalLoads = new();
    private MailRulesEditorOriginalLoad? mailRulesEditorFirstUnarchivedLoad;

    private Task TrackMailRulesEditorOriginalLoad(long generation, CancellationToken cancellationToken,
        long consumedEditorThroughRevision, bool preserveConsumedOnFailure, MailRulesEditorOriginalAction? parent)
    {
        RetireSupersededMailRulesEditorSuccessOnlyOwners();
        if (parent is not null && (!ReferenceEquals(parent.OriginalHost, this) ||
            !ReferenceEquals(parent.ActualRuleOwner, mailRuleService)))
            throw new InvalidOperationException("Keep the same original Rules action and actual service owner for its reload.");
        var original = new MailRulesEditorOriginalLoad(generation, cancellationToken,
            consumedEditorThroughRevision, preserveConsumedOnFailure, parent);
        mailRulesEditorFirstUnarchivedLoad ??= original;
        try
        {
            mailRulesEditorOriginalLoads.Add(original);
            parent?.RetainOriginalNestedLoad(original);
            if (ReferenceEquals(mailRulesEditorFirstUnarchivedLoad, original)) mailRulesEditorFirstUnarchivedLoad = null;
        }
        catch (Exception failure) { original.BookkeepingFailure ??= failure; throw; }
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actualFullTask = RunOriginalAsync();
        original.ActualFullTask = actualFullTask; // before the genuine read or its first continuation
        try { ObserveMailRulesEditorFinalCommandPublication(actualFullTask); }
        catch (Exception error)
        {
            original.BookkeepingFailure ??= error;
            start.TrySetException(error);
            throw;
        }
        start.TrySetResult(true);
        return actualFullTask;

        async Task RunOriginalAsync()
        {
            try
            {
                await start.Task;
                await LoadMailRulesGenerationOriginalCoreAsync(generation, cancellationToken,
                    consumedEditorThroughRevision, preserveConsumedOnFailure, original);
                original.FullReturnObserved = true;
            }
            catch (Exception failure) { original.BodyOrProjectionFailure ??= failure; throw; }
        }
    }
}
