using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record OriginalMoveUndoOrigin(
        OriginalMoveBatchEffectReceipt Batch, MailContentListReceipt? List,
        IReadOnlyList<OriginalMoveUndoPlacementClaim> Claims,
        AccountNodeViewModel? Account, string? AccountIncarnationId,
        long AccountSetterRevision,
        long AccountIntentRevision, MessageRowViewModel? SelectedMessage,
        long MessageSetterRevision, long MessageStorageRevision,
        long BulkSelectionIntentRevision, long LegacyUndoRevision,
        long HeadlineVersion, MailRefreshUndoActivity? RefreshPolicy);

    private sealed record OriginalMoveUndoPreparedItem(
        MessageMoveRowEffectReceipt Original, MailMessageSummary Current,
        MailFolder[] Folders, MailFolder Destination,
        string ExpectedPlacementGeneration);

    private sealed record OriginalMoveUndoPlacementClaim(
        MessageMoveRowEffectReceipt Original, string ExpectedGeneration);

    private sealed record ProvenRestoredPlacement(
        MessageMoveRowEffectReceipt Original,
        MessageMoveRowEffectReceipt Restored, string AfterGeneration);

    private sealed record OriginalMoveUndoBatchEffectReceipt(
        long Admission, long OriginalMoveAdmission,
        IReadOnlyList<MessageMoveRowEffectReceipt> OriginalRows,
        IReadOnlyList<MessageMoveRowEffectReceipt> Rows);

    private long originalMoveUndoAdmission;
    private CancellationTokenSource? originalMoveUndoCancellation;

    private OriginalMoveBatchEffectReceipt? LatestOriginalMoveUndoBatch()
    {
        lock (originalMoveGate)
        {
            for (var index = originalMoveOutcomes.Count - 1; index >= 0; index--)
            {
                var batch = originalMoveOutcomes[index];
                if (originalMoveUndoAttempted.Contains(batch.Admission) ||
                    batch.Rows.All(row => row.StoreEffect.Disposition ==
                        MessageMoveEffectDisposition.NoEffect)) continue;
                return batch;
            }
            return null;
        }
    }

    private bool HasOriginalMoveUndoRecord() =>
        Volatile.Read(ref originalMoveUndoNeedsReview) ||
        LatestOriginalMoveUndoBatch() is not null;

    private static bool HasExactUndoAuthority(OriginalMoveBatchEffectReceipt batch) =>
        batch.Rows.Any(row => row.StoreEffect.Disposition ==
            MessageMoveEffectDisposition.Committed) &&
        batch.Rows.All(row => row.StoreEffect.Disposition ==
            MessageMoveEffectDisposition.NoEffect ||
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed &&
            !row.EffectIdentityHeld && !row.UndoPlacementHeld &&
            !row.StoreEffect.CleanupHeld && !row.IssuerCleanupHeld &&
            IsCanonicalMovePlacement(row.StoreEffect.PreviousPlacementGeneration) &&
            (row.AdmittedWriter?.ProviderKind != MailProviderKind.ImapSmtp ||
             row.OriginalOperation is { } originalOperation &&
             string.Equals(originalOperation.Id,
                 row.StoreEffect.CommittedQueueOperationId, StringComparison.Ordinal) &&
             originalOperation.CreationIdentity == row.AdmittedWriter &&
             row.StoreEffect.CommittedImapSourceLocation is { } sourceLocation &&
             string.Equals(sourceLocation.FolderProviderPath,
                 row.ExpectedRoute.SourceFolderProviderPath, StringComparison.Ordinal) &&
             string.Equals(sourceLocation.ProviderMessageId,
                 row.ExpectedRoute.SourceProviderMessageId, StringComparison.Ordinal) &&
             IsCanonicalMovePlacement(
                 row.StoreEffect.CommittedLocalAccountGeneration)) &&
            !string.Equals(row.StoreEffect.PreviousPlacementGeneration,
                row.StoreEffect.CommittedPlacementGeneration,
                StringComparison.Ordinal));

    private static bool IsProvenNoEffectUndo(
        IReadOnlyList<MessageMoveRowEffectReceipt> rows, int expectedCount) =>
        expectedCount > 0 && rows.Count == expectedCount &&
        rows.All(row => row.StoreEffect.Disposition ==
                MessageMoveEffectDisposition.NoEffect &&
            !row.EffectIdentityHeld && !row.IssuerCleanupHeld &&
            !row.StoreEffect.CleanupHeld &&
            row.StoreEffect.CommittedQueueOperationId is null &&
            row.StoreEffect.CommittedPlacementGeneration is null &&
            row.StoreEffect.PreviousPlacementGeneration is null);

    private static bool SameUndoMessageAndWriter(
        MessageMoveRowEffectReceipt left, MessageMoveRowEffectReceipt right) =>
        string.Equals(left.AccountId, right.AccountId, StringComparison.Ordinal) &&
        string.Equals(left.AccountIncarnationId, right.AccountIncarnationId,
            StringComparison.Ordinal) &&
        string.Equals(left.MessageId, right.MessageId, StringComparison.Ordinal) &&
        string.Equals(left.ExpectedLocalIncarnationToken,
            right.ExpectedLocalIncarnationToken, StringComparison.Ordinal) &&
        Equals(left.AdmittedWriter, right.AdmittedWriter);

    private static bool DestinationMatchesSource(
        MessageMoveRowEffectReceipt earlier, MessageMoveRowEffectReceipt later) =>
        SameUndoMessageAndWriter(earlier, later) &&
        string.Equals(earlier.DestinationFolderId,
            later.ObservedSourceFolderId, StringComparison.Ordinal) &&
        earlier.ExpectedRoute.DestinationFolderKind ==
            later.ExpectedRoute.SourceFolderKind &&
        string.Equals(earlier.ExpectedRoute.DestinationFolderProviderPath,
            later.ExpectedRoute.SourceFolderProviderPath, StringComparison.Ordinal);

    private static bool IsExactRestorationLink(
        MessageMoveRowEffectReceipt original,
        MessageMoveRowEffectReceipt restored, string consumedGeneration) =>
        SameUndoMessageAndWriter(original, restored) &&
        original.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed &&
        restored.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed &&
        !original.EffectIdentityHeld && !original.UndoPlacementHeld &&
        !original.StoreEffect.CleanupHeld && !original.IssuerCleanupHeld &&
        !restored.EffectIdentityHeld && !restored.UndoPlacementHeld &&
        !restored.StoreEffect.CleanupHeld && !restored.IssuerCleanupHeld &&
        string.Equals(restored.ObservedSourceFolderId,
            original.DestinationFolderId, StringComparison.Ordinal) &&
        string.Equals(restored.DestinationFolderId,
            original.ObservedSourceFolderId, StringComparison.Ordinal) &&
        restored.ExpectedRoute.SourceFolderKind ==
            original.ExpectedRoute.DestinationFolderKind &&
        restored.ExpectedRoute.DestinationFolderKind ==
            original.ExpectedRoute.SourceFolderKind &&
        string.Equals(restored.ExpectedRoute.SourceFolderProviderPath,
            original.ExpectedRoute.DestinationFolderProviderPath,
            StringComparison.Ordinal) &&
        string.Equals(restored.ExpectedRoute.DestinationFolderProviderPath,
            original.ExpectedRoute.SourceFolderProviderPath,
            StringComparison.Ordinal) &&
        IsCanonicalMovePlacement(original.StoreEffect.PreviousPlacementGeneration) &&
        IsCanonicalMovePlacement(restored.StoreEffect.PreviousPlacementGeneration) &&
        !string.Equals(original.StoreEffect.PreviousPlacementGeneration,
            original.StoreEffect.CommittedPlacementGeneration,
            StringComparison.Ordinal) &&
        !string.Equals(restored.StoreEffect.CommittedPlacementGeneration,
            consumedGeneration, StringComparison.Ordinal) &&
        string.Equals(restored.StoreEffect.PreviousPlacementGeneration,
            consumedGeneration, StringComparison.Ordinal);

    private static bool TryResolveOriginalMoveUndoPlacement(
        MessageMoveRowEffectReceipt original, string afterMove,
        IReadOnlyDictionary<string, ProvenRestoredPlacement> successors,
        IReadOnlySet<string> brokenPredecessors, out string consumed)
    {
        consumed = afterMove;
        var landing = original;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            if (!IsCanonicalMovePlacement(consumed) ||
                brokenPredecessors.Contains(consumed) ||
                !visited.Add(consumed)) return false;
            if (!successors.TryGetValue(consumed, out var successor)) return true;
            // The next move must have left the exact placement reached by the
            // previous acknowledged restore, not merely the same message ID.
            if (!DestinationMatchesSource(landing, successor.Original) ||
                !IsCanonicalMovePlacement(successor.AfterGeneration) ||
                !string.Equals(successor.Restored.StoreEffect.CommittedPlacementGeneration,
                    successor.AfterGeneration, StringComparison.Ordinal)) return false;
            landing = successor.Restored;
            consumed = successor.AfterGeneration;
        }
    }

    private OriginalMoveUndoPlacementClaim[]? CaptureOriginalMoveUndoPlacementClaims(
        OriginalMoveBatchEffectReceipt target)
    {
        OriginalMoveBatchEffectReceipt[] batches;
        OriginalMoveUndoBatchEffectReceipt[] outcomes;
        lock (originalMoveGate)
        {
            batches = originalMoveOutcomes.ToArray();
            outcomes = originalMoveUndoOutcomes.ToArray();
        }
        var byAdmission = batches.ToDictionary(batch => batch.Admission);
        var successors = new Dictionary<string, ProvenRestoredPlacement>(
            StringComparer.Ordinal);
        var brokenPredecessors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var outcome in outcomes)
        {
            // A fully proved no-effect attempt remains a retained, explicit
            // retry history entry; it did not advance any placement chain.
            if (IsProvenNoEffectUndo(outcome.Rows,
                    outcome.OriginalRows.Count)) continue;
            if (!byAdmission.TryGetValue(outcome.OriginalMoveAdmission,
                    out var admittedBatch) ||
                outcome.OriginalRows.Count != outcome.Rows.Count)
                continue;
            for (var index = 0; index < outcome.Rows.Count; index++)
            {
                var original = outcome.OriginalRows[index];
                var restored = outcome.Rows[index];
                var predecessor = original.StoreEffect.PreviousPlacementGeneration;
                var afterMove = original.StoreEffect.CommittedPlacementGeneration;
                if (!IsCanonicalMovePlacement(predecessor) ||
                    !IsCanonicalMovePlacement(afterMove)) continue;
                if (!admittedBatch.Rows.Any(row => ReferenceEquals(row, original)) ||
                    brokenPredecessors.Contains(predecessor))
                {
                    brokenPredecessors.Add(predecessor);
                    continue;
                }
                if (!TryResolveOriginalMoveUndoPlacement(original, afterMove!,
                        successors, brokenPredecessors, out var consumed))
                {
                    brokenPredecessors.Add(predecessor!);
                    continue;
                }
                if (!IsExactRestorationLink(original, restored, consumed) ||
                    !IsCanonicalMovePlacement(
                        restored.StoreEffect.CommittedPlacementGeneration) ||
                    string.Equals(predecessor,
                        restored.StoreEffect.CommittedPlacementGeneration,
                        StringComparison.Ordinal) ||
                    successors.ContainsKey(predecessor!))
                {
                    brokenPredecessors.Add(predecessor!);
                    continue;
                }
                successors.Add(predecessor!, new ProvenRestoredPlacement(original,
                    restored,
                    restored.StoreEffect.CommittedPlacementGeneration!));
            }
        }
        var claims = new List<OriginalMoveUndoPlacementClaim>();
        foreach (var original in target.Rows.Where(row =>
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed))
        {
            var afterMove = original.StoreEffect.CommittedPlacementGeneration;
            if (!IsCanonicalMovePlacement(afterMove) ||
                !TryResolveOriginalMoveUndoPlacement(original, afterMove!,
                    successors, brokenPredecessors, out var consumed)) return null;
            claims.Add(new OriginalMoveUndoPlacementClaim(original, consumed));
        }
        return claims.ToArray();
    }

    private OriginalMoveUndoOrigin? CaptureOriginalMoveUndoOrigin()
    {
        if (!IsCurrentOriginalMoveActor ||
            Volatile.Read(ref originalMoveListNeedsPostEffectRefresh) ||
            IsBulkActionRunning || IsAccountLifecycleBusy ||
            LatestOriginalMoveUndoBatch() is not { } batch ||
            !HasExactUndoAuthority(batch) ||
            Volatile.Read(ref originalMoveUndoNeedsReview) ||
            Interlocked.Read(ref legacyUndoMutationRevision) != batch.LegacyUndoRevision)
            return null;
        var claims = CaptureOriginalMoveUndoPlacementClaims(batch);
        if (claims is null) return null;
        var account = selectedAccount;
        var origin = new OriginalMoveUndoOrigin(batch, mailContentListReceipt,
            claims,
            account, account?.AccountIncarnationId,
            selectedAccountSetterRevision, selectedAccountSelectionIntentRevision,
            selectedMessage, selectedMessageSetterRevision,
            selectedMessageStorageRevision,
            Interlocked.Read(ref bulkSelectionIntentRevision),
            batch.LegacyUndoRevision,
            Interlocked.Read(ref forwardStatusAssignmentVersion),
            Volatile.Read(ref mailRefreshUndoActivity));
        return OwnsOriginalMoveUndoAdmission(origin) ? origin : null;
    }

    private bool OwnsOriginalMoveUndoView(OriginalMoveUndoOrigin origin) =>
        IsCurrentOriginalMoveActor &&
        origin.List is not null &&
        ReferenceEquals(mailContentListReceipt, origin.List) &&
        OwnsMailContentListReceipt(origin.List) &&
        ReferenceEquals(selectedAccount, origin.Account) &&
        (origin.Account is null || Accounts.Contains(origin.Account)) &&
        string.Equals(origin.Account?.AccountIncarnationId,
            origin.AccountIncarnationId, StringComparison.Ordinal) &&
        selectedAccountSetterRevision == origin.AccountSetterRevision &&
        selectedAccountSelectionIntentRevision == origin.AccountIntentRevision &&
        ReferenceEquals(selectedMessage, origin.SelectedMessage) &&
        selectedMessageSetterRevision == origin.MessageSetterRevision &&
        selectedMessageStorageRevision == origin.MessageStorageRevision &&
        Interlocked.Read(ref bulkSelectionIntentRevision) ==
            origin.BulkSelectionIntentRevision &&
        Interlocked.Read(ref legacyUndoMutationRevision) ==
            origin.LegacyUndoRevision;

    private bool OwnsOriginalMoveUndoAdmission(OriginalMoveUndoOrigin origin) =>
        IsCurrentOriginalMoveActor &&
        !IsBulkActionRunning && !IsAccountLifecycleBusy &&
        !Volatile.Read(ref originalMoveListNeedsPostEffectRefresh) &&
        !Volatile.Read(ref originalMoveUndoNeedsReview) &&
        Interlocked.Read(ref legacyUndoMutationRevision) ==
            origin.LegacyUndoRevision &&
        ReferenceEquals(LatestOriginalMoveUndoBatch(), origin.Batch) &&
        HasExactUndoAuthority(origin.Batch) &&
        OwnsMailRefreshUndoPolicy(origin.Batch, origin.RefreshPolicy);

    private Task StartOriginalMoveUndoAsync()
    {
        if (!IsCurrentOriginalMoveActor || !CanUndoMessage) return Task.CompletedTask;
        var origin = CaptureOriginalMoveUndoOrigin();
        if (origin is null)
        {
            // Legacy Rule/Cleaning entries are preserved but lack an original
            // account, placement and writer receipt. No ID-only restore runs.
            var version = Interlocked.Read(ref forwardStatusAssignmentVersion);
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) == version)
                try { SetStatusText(
                    "Undo needs review: the original message placement or selected writer is unverified. No restore was started.",
                    assignment => assignment == version + 1 &&
                        IsCurrentOriginalMoveActor && CanUndoMessage); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            return Task.CompletedTask;
        }

        TaskCompletionSource<bool>? settlement = null;
        CancellationTokenSource? cancellation = null;
        long admission = 0;
        lock (originalMoveGate)
        {
            if (!originalMoveClosed && originalMoveSettlement is null &&
                originalMoveUndoSettlement is null &&
                originalMoveUndoOutcomes.Sum(item => item.Rows.Count) +
                    origin.Batch.Rows.Count <= MaxRetainedOriginalMoveRows)
            {
                bool hasHandoff;
                try { hasHandoff = EnsureOriginalMoveHandoff(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { hasHandoff = false; }
                if (hasHandoff)
                {
                    try
                    {
                        cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                            startupLifetimeCancellation.Token);
                        settlement = new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        admission = checked(++originalMoveUndoAdmission);
                        originalMoveUndoSettlement = settlement;
                        originalMoveUndoCancellation = cancellation;
                        isMessageUndoRunning = true;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        cancellation?.Dispose();
                        cancellation = null;
                        settlement = null;
                    }
                }
            }
        }
        if (settlement is null || cancellation is null)
        {
            var version = origin.HeadlineVersion;
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) == version &&
                OwnsOriginalMoveUndoAdmission(origin) &&
                OwnsOriginalMoveUndoView(origin))
                try { SetStatusText(
                    "Undo is waiting for the current mail action or retained-result capacity. No restore was started.",
                    assignment => assignment == version + 1 &&
                        OwnsOriginalMoveUndoAdmission(origin) &&
                        OwnsOriginalMoveUndoView(origin)); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            return Task.CompletedTask;
        }
        var running = RunOriginalMoveUndoAsync(origin, admission,
            settlement, cancellation);
        try { OnPropertyChanged(nameof(CanUndoMessage)); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
        return running;
    }

    private async Task RunOriginalMoveUndoAsync(OriginalMoveUndoOrigin origin,
        long admission, TaskCompletionSource<bool> settlement,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var effectStarted = false;
        try
        {
            if (!OwnsOriginalMoveUndoAdmission(origin)) return;
            var prepared = new List<OriginalMoveUndoPreparedItem>();
            try
            {
                foreach (var claim in origin.Claims)
                {
                    var original = claim.Original;
                    var current = (await queryService.ReadMessageAsync(
                        original.MessageId, token))?.Summary;
                    if (current is null ||
                        !string.Equals(current.AccountId, original.AccountId,
                            StringComparison.Ordinal) ||
                        !string.Equals(current.LocalIncarnationToken,
                            original.ExpectedLocalIncarnationToken,
                            StringComparison.Ordinal) ||
                        !string.Equals(current.FolderId,
                            original.DestinationFolderId, StringComparison.Ordinal))
                        throw new InvalidOperationException("The original message changed before restore.");
                    var folders = (await queryService.ListFoldersAsync(
                        original.AccountId, token)).ToArray();
                    var source = folders.Where(folder =>
                        string.Equals(folder.Id, original.DestinationFolderId,
                            StringComparison.Ordinal) &&
                        string.Equals(folder.AccountId, original.AccountId,
                            StringComparison.Ordinal) &&
                        folder.Kind == original.ExpectedRoute.DestinationFolderKind &&
                        string.Equals(folder.ProviderPath ?? folder.Name,
                            original.ExpectedRoute.DestinationFolderProviderPath,
                            StringComparison.Ordinal)).Take(2).ToArray();
                    var destination = folders.Where(folder =>
                        string.Equals(folder.Id, original.ObservedSourceFolderId,
                            StringComparison.Ordinal) &&
                        string.Equals(folder.AccountId, original.AccountId,
                            StringComparison.Ordinal) &&
                        folder.Kind == original.ExpectedRoute.SourceFolderKind &&
                        string.Equals(folder.ProviderPath ?? folder.Name,
                            original.ExpectedRoute.SourceFolderProviderPath,
                            StringComparison.Ordinal)).Take(2).ToArray();
                    if (source.Length != 1 || destination.Length != 1)
                        throw new InvalidOperationException("An original folder route changed before restore.");
                    prepared.Add(new OriginalMoveUndoPreparedItem(original, current,
                        folders, destination[0], claim.ExpectedGeneration));
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await PublishOriginalMoveOnActorAsync(() =>
                    PublishOriginalMoveUndoStatus(origin, admission,
                        "Undo needs review: the original message or folder changed. No restore was started."));
                return;
            }
            Task<IReadOnlyList<MessageMoveRowEffectReceipt>>? producer = null;
            await PublishOriginalMoveOnActorAsync(() =>
            {
                if (!OwnsOriginalMoveUndoAdmission(origin) ||
                    token.IsCancellationRequested ||
                    admission != Volatile.Read(ref originalMoveUndoAdmission)) return;
                lock (originalMoveGate)
                {
                    if (!ReferenceEquals(originalMoveUndoSettlement, settlement) ||
                        originalMoveUndoAttempted.Contains(origin.Batch.Admission)) return;
                    // A started restore is one-shot even if a later result is
                    // uncertain. This prevents retry by current message ID.
                    originalMoveUndoAttempted.Add(origin.Batch.Admission);
                }
                effectStarted = true;
                producer = AcquireOriginalMoveUndoBatchAsync(prepared);
            });
            if (producer is null)
            {
                if (effectStarted)
                {
                    ReserveOriginalMovePostEffectRefresh();
                    Volatile.Write(ref originalMoveUndoNeedsReview, true);
                }
                return;
            }
            IReadOnlyList<MessageMoveRowEffectReceipt> rows;
            try { rows = await producer; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                ReserveOriginalMovePostEffectRefresh();
                Volatile.Write(ref originalMoveUndoNeedsReview, true);
                return;
            }
            var outcome = new OriginalMoveUndoBatchEffectReceipt(admission,
                origin.Batch.Admission,
                prepared.Select(item => item.Original).ToArray(), rows);
            lock (originalMoveGate)
                originalMoveUndoOutcomes.Add(outcome);
            var allCommitted = rows.Count == prepared.Count &&
                rows.Select((row, index) => row.StoreEffect.Disposition ==
                    MessageMoveEffectDisposition.Committed &&
                    !row.EffectIdentityHeld && !row.UndoPlacementHeld &&
                    !row.StoreEffect.CleanupHeld && !row.IssuerCleanupHeld &&
                    !string.Equals(row.StoreEffect.CommittedPlacementGeneration,
                        prepared[index].ExpectedPlacementGeneration,
                        StringComparison.Ordinal) &&
                    string.Equals(row.StoreEffect.PreviousPlacementGeneration,
                        prepared[index].ExpectedPlacementGeneration,
                        StringComparison.Ordinal)).All(confirmed => confirmed);
            var allProvenNoEffect = IsProvenNoEffectUndo(rows, prepared.Count);
            if (allProvenNoEffect)
            {
                // Keep every typed NoEffect receipt, but the next press is a
                // fresh explicit request against the same original authority.
                // Unknown, partial and cleanup-held effects never get this path.
                lock (originalMoveGate)
                    originalMoveUndoAttempted.Remove(origin.Batch.Admission);
            }
            else if (!allCommitted)
                Volatile.Write(ref originalMoveUndoNeedsReview, true);
            ReserveOriginalMovePostEffectRefresh();
            if (!await PublishOriginalMoveOnActorAsync(() =>
                    PublishOriginalMoveUndoResult(origin, outcome,
                        allCommitted, allProvenNoEffect)))
                Volatile.Write(ref originalMovePresentationNeedsReview, true);
            if (rows.Any(row => row.StoreEffect.Disposition !=
                    MessageMoveEffectDisposition.NoEffect))
            {
                try { await RefreshNotificationBadgeAsync(CancellationToken.None,
                    () => IsCurrentOriginalMoveActor &&
                        admission == Volatile.Read(ref originalMoveUndoAdmission)); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            }
            Task<bool>? reload = null;
            var admitted = await PublishOriginalMoveOnActorAsync(() =>
            {
                if (IsCurrentOriginalMoveActor &&
                    admission == Volatile.Read(ref originalMoveUndoAdmission))
                    reload = LoadFoldersAndMessagesAsync(CancellationToken.None,
                        mayPublishHeadline: () => false);
            });
            // The actor callback can enter a child before its transport reports
            // refusal. Join that child regardless of the handoff receipt.
            if (!admitted)
                Volatile.Write(ref originalMovePresentationNeedsReview, true);
            if (reload is not null)
            {
                try { if (!await reload)
                    Volatile.Write(ref originalMovePresentationNeedsReview, true); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            }
        }
        finally
        {
            try { cancellation.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            lock (originalMoveGate)
            {
                if (ReferenceEquals(originalMoveUndoSettlement, settlement))
                {
                    isMessageUndoRunning = false;
                    originalMoveUndoCancellation = null;
                }
            }
            try
            {
                if (!disposed && !await PublishOriginalMoveOnActorAsync(
                        AnnounceOriginalMoveUndoAvailability))
                    Volatile.Write(ref originalMovePresentationNeedsReview, true);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
            finally
            {
                lock (originalMoveGate)
                {
                    if (ReferenceEquals(originalMoveUndoSettlement, settlement))
                        originalMoveUndoSettlement = null;
                    settlement.TrySetResult(true);
                }
            }
        }
    }

    private async Task<IReadOnlyList<MessageMoveRowEffectReceipt>>
        AcquireOriginalMoveUndoBatchAsync(
            IReadOnlyList<OriginalMoveUndoPreparedItem> items)
    {
        var receipts = new List<MessageMoveRowEffectReceipt>(items.Count);
        foreach (var item in items)
        {
            try
            {
                receipts.Add(item.Original.AdmittedWriter?.ProviderKind ==
                        MailProviderKind.ImapSmtp
                    ? await AcquirePendingOriginalImapUndoReceiptAsync(item)
                    : await AcquireMoveRowEffectReceiptAsync(item.Current,
                        item.Original.AccountIncarnationId, item.Destination,
                        item.Folders, providerReplay: item.Original.AdmittedWriter is not null,
                        isUndoRestore: true, cancellationToken: CancellationToken.None,
                        originalWriter: item.Original.AdmittedWriter,
                        expectedPlacementGeneration: item.ExpectedPlacementGeneration));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var original = item.Original;
                var reverse = new MessageMoveExpectedRoute(
                    original.DestinationFolderId,
                    original.ExpectedRoute.DestinationFolderKind,
                    original.ExpectedRoute.DestinationFolderProviderPath,
                    item.Current.ProviderMessageId ?? item.Current.Id, null,
                    original.ExpectedRoute.SourceFolderKind,
                    original.ExpectedRoute.SourceFolderProviderPath);
                receipts.Add(new MessageMoveRowEffectReceipt(original.AccountId,
                    original.AccountIncarnationId, original.MessageId,
                    original.ExpectedLocalIncarnationToken, reverse,
                    original.DestinationFolderId, original.ObservedSourceFolderId,
                    item.Destination.Name, MessageOperationKind.Restore,
                    new MessageMoveEffectResult(
                        MessageMoveEffectDisposition.Unconfirmed,
                        original.AccountId, original.MessageId,
                        original.ObservedSourceFolderId, null, null, null,
                        false, error.GetType().Name),
                    original.AdmittedWriter, true, false, null));
            }
        }
        return receipts.ToArray();
    }

    private void PublishOriginalMoveUndoStatus(OriginalMoveUndoOrigin origin,
        long admission, string copy)
    {
        if (admission != Volatile.Read(ref originalMoveUndoAdmission) ||
            !OwnsOriginalMoveUndoAdmission(origin) ||
            !OwnsOriginalMoveUndoView(origin)) return;
        var version = origin.HeadlineVersion;
        if (Interlocked.Read(ref forwardStatusAssignmentVersion) == version)
            SetStatusText(copy, assignment => assignment == version + 1 &&
                admission == Volatile.Read(ref originalMoveUndoAdmission) &&
                OwnsOriginalMoveUndoAdmission(origin) &&
                OwnsOriginalMoveUndoView(origin));
    }

    private void PublishOriginalMoveUndoResult(OriginalMoveUndoOrigin origin,
        OriginalMoveUndoBatchEffectReceipt outcome, bool allCommitted,
        bool allProvenNoEffect)
    {
        if (!IsCurrentOriginalMoveActor ||
            outcome.Admission != Volatile.Read(ref originalMoveUndoAdmission)) return;
        var committed = outcome.Rows.Count(row => row.StoreEffect.Disposition ==
            MessageMoveEffectDisposition.Committed && !row.EffectIdentityHeld);
        var missing = Math.Max(0, origin.Batch.Rows.Count(row =>
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Committed) -
            outcome.Rows.Count);
        var uncertain = missing + outcome.Rows.Count(row =>
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.Unconfirmed ||
            row.EffectIdentityHeld);
        var held = outcome.Rows.Select((row, index) =>
            row.UndoPlacementHeld || row.StoreEffect.CleanupHeld ||
            row.IssuerCleanupHeld || index < origin.Claims.Count &&
            !string.Equals(row.StoreEffect.PreviousPlacementGeneration,
                origin.Claims[index].ExpectedGeneration,
                StringComparison.Ordinal)).Count(isHeld => isHeld);
        var notRestored = outcome.Rows.Count(row =>
            row.StoreEffect.Disposition == MessageMoveEffectDisposition.NoEffect);
        var unexpected = Math.Max(0, outcome.Rows.Count -
            origin.Batch.Rows.Count(row => row.StoreEffect.Disposition ==
                MessageMoveEffectDisposition.Committed));
        try { AddAudit("User", "Undo original message move",
            $"{committed} local restore(s); {uncertain} unconfirmed; {held} placement or cleanup hold(s); {notRestored} not restored; {unexpected} excess receipt(s)."); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Volatile.Write(ref originalMovePresentationNeedsReview, true); }
        if (!OwnsOriginalMoveUndoView(origin)) return;
        var copy = allProvenNoEffect
            ? "No local restore occurred. Refresh mail to review the original placement; then Undo can be pressed again for the same exact move."
            : allCommitted && outcome.Rows.All(row =>
                row.StoreEffect.CancelledOriginalQueueOperationId is not null)
            ? ShellLocalization.Format("mail.bulk.original-move.pending-cancelled",
                [committed.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text
            : allCommitted
            ? $"{committed} original local move(s) restored. Queued provider replay, if any, is not yet confirmed delivered."
            : $"{committed} local restore(s) confirmed; {uncertain} unconfirmed, {held} placement or cleanup hold(s), {notRestored} not restored, and {unexpected} excess receipt(s). Review mail before another action.";
        var version = origin.HeadlineVersion;
        if (Interlocked.Read(ref forwardStatusAssignmentVersion) == version)
            SetStatusText(copy, assignment => assignment == version + 1 &&
                OwnsOriginalMoveUndoView(origin));
    }

    private void AnnounceOriginalMoveUndoAvailability()
    {
        if (!IsCurrentOriginalMoveActor) return;
        OnPropertyChanged(nameof(HasUndo));
        if (!IsCurrentOriginalMoveActor) return;
        OnPropertyChanged(nameof(CanUndoMessage));
        if (!IsCurrentOriginalMoveActor) return;
        UndoCommand.NotifyCanExecuteChanged();
    }
}
