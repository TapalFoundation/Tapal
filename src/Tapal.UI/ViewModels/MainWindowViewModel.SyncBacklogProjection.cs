using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long SyncBacklogCollectionRevision =>
        ((MailRefreshProjectionCollection<SyncBacklogItemViewModel>)SyncBacklog).MutationRevision;

    // Keep the original follow-up policies and shared actor/full-close handoff.
    // The no-binding design path retains its original synchronous publication.
    private Task<bool> PublishSyncBacklogUiAsync(
        MailFollowupOrigin? origin, Func<Func<bool>, bool> publication)
    {
        if (origin is MailRefreshPublicationWitness or OriginalStateBatchFollowup ||
            statusPresentationActor is null)
            return PublishMailRefreshUiAsync(origin, publication);
        bool Owns() => CanContinuePublicBacklogWork() &&
            (origin is null || OwnsMailFollowupOrigin(origin));
        return PublishMailContentRefreshProjectionAsync(
            () => Owns() && publication(Owns) && Owns(),
            origin?.Token ?? CancellationToken.None);
    }

    private bool PublishSyncBacklogPage(QueuedOperationSummaryPage page,
        long originalCollectionRevision, Func<bool> sourceOwns)
    {
        var expectedRevision = originalCollectionRevision;
        var mutationEntered = false;
        bool Owns() => CanContinuePublicBacklogWork() && sourceOwns() &&
            (SyncBacklogCollectionRevision == expectedRevision ||
             mutationEntered && SyncBacklogCollectionRevision == unchecked(expectedRevision + 1));
        if (!Owns()) return false;

        // Prepare only on the original publication actor. A selection made
        // during the query is the actual current object, not a captured Id.
        var summaries = page.Items.ToArray();
        if (!Owns()) return false;
        var originalRows = SyncBacklog.ToArray();
        var usedRows = new HashSet<SyncBacklogItemViewModel>(ReferenceEqualityComparer.Instance);
        var rows = new List<(SyncBacklogItemViewModel Row, QueuedMailOperationSummary Summary, bool Reused)>();
        foreach (var summary in summaries)
        {
            if (!Owns()) return false;
            var matches = originalRows.Where(row => !usedRows.Contains(row) && row.CanRefreshFrom(summary))
                .Take(2).ToArray();
            var unique = summaries.Count(candidate =>
                SyncBacklogItemViewModel.SameObservedIdentity(candidate, summary)) == 1;
            var reused = unique && matches.Length == 1;
            var row = reused ? matches[0] : new SyncBacklogItemViewModel(summary);
            usedRows.Add(row);
            rows.Add((row, summary, reused));
        }
        if (!Owns()) return false;

        foreach (var entry in rows)
        {
            if (!Owns()) return false;
            if (!entry.Reused) continue;
            // Revoke the old review BEFORE any row-snapshot callback. A newer
            // callback-created decision is never unconditionally cleared later.
            if (ReferenceEquals(selectedSyncBacklogItem, entry.Row))
            {
                var selectionIntent = Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision);
                bool OwnsChoice() => Owns() &&
                    Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision) == selectionIntent &&
                    ReferenceEquals(selectedSyncBacklogItem, entry.Row);
                if (OwnsChoice())
                {
                    pendingReviewedRetryDecision = null;
                    _ = TrySetIsReviewedOperationRetryConfirmationOpenOwned(false, OwnsChoice);
                }
            }
            if (!Owns()) return false;
            if (!entry.Row.TryRefreshFrom(entry.Summary, Owns)) return false;
        }

        bool Mutate(Action effect)
        {
            if (!Owns()) return false;
            mutationEntered = true;
            try
            {
                if (!MutateMailRefreshCollection(SyncBacklog, effect, Owns)) return false;
                expectedRevision = SyncBacklogCollectionRevision;
                return true;
            }
            finally { mutationEntered = false; }
        }

        bool Remove(int index, bool onlyUnselected, out SyncBacklogItemViewModel? removed)
        {
            removed = null;
            SyncBacklogItemViewModel? actualRemoved = null;
            SyncBacklogItemViewModel? lostChoice = null;
            long lostIntent = 0;
            var accepted = Mutate(() =>
            {
                var row = SyncBacklog[index];
                // No callback lies between this actual selection check and
                // removal. Replanning never removes a surviving chosen row.
                if (onlyUnselected && ReferenceEquals(selectedSyncBacklogItem, row)) return;
                if (ReferenceEquals(selectedSyncBacklogItem, row))
                {
                    lostChoice = row;
                    lostIntent = Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision);
                }
                actualRemoved = row;
                SyncBacklog.RemoveAt(index);
            });
            removed = actualRemoved;
            if (actualRemoved is null) return Owns(); // a newly chosen row: replan, do not restore
            if (!accepted) return false;
            if (lostChoice is not null && ReferenceEquals(selectedSyncBacklogItem, lostChoice) &&
                Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision) == lostIntent)
            {
                // Native removal may already have selected null. The headless
                // fallback uses this exact PRE-removal intent and accepts only
                // the original setter's own next assignment, never latest state.
                bool OwnsLostChoice() => Owns() &&
                    (Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision) == lostIntent &&
                     ReferenceEquals(selectedSyncBacklogItem, lostChoice) ||
                     Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision) == unchecked(lostIntent + 1) &&
                     (ReferenceEquals(selectedSyncBacklogItem, lostChoice) || selectedSyncBacklogItem is null));
                _ = TrySetSelectedSyncBacklogItemOwned(null, OwnsLostChoice);
            }
            return Owns();
        }

        // Remove only rows absent from this actual page. No unrelated first
        // row is selected when a genuinely lost choice disappears.
        var desiredRows = new HashSet<SyncBacklogItemViewModel>(
            rows.Select(entry => entry.Row), ReferenceEqualityComparer.Instance);
        for (var index = SyncBacklog.Count - 1; index >= 0; index--)
        {
            if (!Owns()) return false;
            if (!desiredRows.Contains(SyncBacklog[index]) && !Remove(index, false, out _)) return false;
        }

        var destination = 0;
        while (destination < rows.Count)
        {
            if (!Owns()) return false;
            var desired = rows[destination].Row;
            if (destination < SyncBacklog.Count && ReferenceEquals(SyncBacklog[destination], desired))
            {
                destination++;
                continue;
            }
            var actualIndex = SyncBacklog.IndexOf(desired);
            if (actualIndex < 0)
            {
                if (!Mutate(() => SyncBacklog.Insert(destination, desired))) return false;
                continue;
            }
            // Move is intentionally not used: reorder OTHER rows around the
            // surviving selected object with ordinary nonselected Remove/Insert.
            var removeIndex = ReferenceEquals(selectedSyncBacklogItem, desired)
                ? destination : actualIndex;
            var insertIndex = removeIndex == destination ? actualIndex : destination;
            if (!Remove(removeIndex, true, out var moving)) return false;
            if (moving is null) continue; // actual choice changed before the effect
            if (!Mutate(() => SyncBacklog.Insert(insertIndex, moving))) return false;
        }
        if (!Owns()) return false;
        nextSyncBacklogRowId = page.NextRowId;
        // This actual notice also refreshes native row tokens/generations when
        // only a snapshot changed and no collection/cursor/text value changed.
        OnPropertyChanged(nameof(HasMoreSyncBacklogItems));
        if (!Owns()) return false;
        LoadMoreSyncBacklogItemsCommand.NotifyCanExecuteChanged();
        if (!Owns()) return false;
        var selected = selectedSyncBacklogItem;
        var selectionRevision = Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision);
        var display = selected?.DisplayIdentity;
        bool OwnsSelected() => Owns() &&
            Interlocked.Read(ref selectedSyncBacklogItemRefreshRevision) == selectionRevision &&
            ReferenceEquals(selectedSyncBacklogItem, selected) &&
            (selected is null || ReferenceEquals(selected.DisplayIdentity, display));
        NotifySyncBacklogStateChanged(OwnsSelected);
        if (!Owns()) return false;
        var summaryText = summaries.Length == 0
            ? HasProviderIdentityRecoveryCases
                ? "No queued actions remain. Some message locations still need review."
                : "No pending mail work is waiting."
            : HasMoreSyncBacklogItems
                ? $"Showing the first {summaries.Length} queued mail actions. Load more to inspect later entries."
                : summaries.Length == 1
                    ? "1 pending mail action is waiting or scheduled."
                    : $"{summaries.Length} pending mail actions are waiting or scheduled.";
        return TrySetSyncBacklogSummaryOwned(summaryText, Owns);
    }
}
