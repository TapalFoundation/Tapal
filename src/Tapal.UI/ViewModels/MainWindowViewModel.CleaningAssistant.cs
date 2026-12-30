using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long cleaningOperationProgressRequestRevision;

    private async Task LoadCleaningAssistantAsync(
        CancellationToken cancellationToken,
        Action? onBeforeProjectGroups = null,
        Action? onAfterProjectGroups = null)
    {
        if (!initialized)
        {
            return;
        }

        await cleaningAssistantLoadLock.WaitAsync(cancellationToken);
        CancellationTokenSource? scanCts = null;
        try
        {
            scanCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            activeCleaningAssistantScanCts = scanCts;
            IsCleaningAssistantScanRunning = true;
            var progress = new Progress<CleaningAssistantScanProgress>(scanProgress =>
            {
                if (!ReferenceEquals(activeCleaningAssistantScanCts, scanCts))
                {
                    return;
                }

                var scanLimit = Math.Min(scanProgress.TotalAvailable, CleaningAssistantInteractiveMaxMessages);
                var availableSuffix = scanProgress.TotalAvailable > CleaningAssistantInteractiveMaxMessages
                    ? $" from {scanProgress.TotalAvailable.ToString("N0", CultureInfo.CurrentCulture)} available"
                    : string.Empty;
                CleaningLoading.SetLoading(
                    $"Scanned {scanProgress.TotalScanned.ToString("N0", CultureInfo.CurrentCulture)} of {scanLimit.ToString("N0", CultureInfo.CurrentCulture)} local messages{availableSuffix}; " +
                    $"inspected {scanProgress.RawHeadersInspected.ToString("N0", CultureInfo.CurrentCulture)} safe header sets. No mail changes during scanning.");
            });
            var request = new CleaningAssistantScanRequest(
                MaxMessages: CleaningAssistantInteractiveMaxMessages,
                PageSize: 5_000,
                MaxRawHeaderReads: 10_000,
                MaxGroups: 40);
            var result = await Task.Run(
                () => cleaningAssistantService.ScanAsync(request, scanCts.Token, progress),
                scanCts.Token);

            latestCleaningScanGroups = result.Groups;
            cleaningDashboardTotalAvailable = result.TotalAvailable;
            cleaningDashboardTotalScanned = result.TotalScanned;
            cleaningDashboardRawHeadersInspected = result.RawHeadersInspected;
            cleaningDashboardLastScanUtc = result.GeneratedAtUtc;

            CleaningPreferenceDocument preferenceDocument;
            try
            {
                preferenceDocument = await cleaningPreferenceService.LoadAsync(cancellationToken);
                UpdateCleaningPreferencePresentation(preferenceDocument);
            }
            catch (Exception exception) when (IsPrivateDocumentFailure(exception))
            {
                preferenceDocument = new CleaningPreferenceDocument(
                    CleaningPreferenceService.CurrentSchemaVersion,
                    []);
                CleaningPreferenceSummary =
                    "Private cleanup decisions are held until secure storage is restored. The original file was retained.";
                CleaningLegacyChoices = [];
                CleaningSavedChoices = [];
                AddAudit("TAPAL", "Cleaning preferences held", exception.GetType().Name);
            }

            onBeforeProjectGroups?.Invoke();
            ProjectCleaningPreferenceGroups(preferenceDocument, SelectedCleaningGroup?.Id);
            onAfterProjectGroups?.Invoke();
            CleaningAssistantSummary =
                $"{result.TotalScanned.ToString(CultureInfo.InvariantCulture)} of {result.TotalAvailable.ToString(CultureInfo.InvariantCulture)} local message(s) scanned; " +
                $"{CleaningGroups.Count.ToString(CultureInfo.InvariantCulture)} cleanup group(s); " +
                $"{result.RawHeadersInspected.ToString(CultureInfo.InvariantCulture)} raw header set(s) inspected.";
            IReadOnlyList<CleaningAssistantRunSnapshot> recentRuns;
            try
            {
                recentRuns = await cleaningAssistantService.ListRecentRunsAsync(cancellationToken);
                CleaningAssistantRunHistorySummary = BuildCleaningAssistantRunHistorySummary(recentRuns);
            }
            catch (Exception exception) when (IsPrivateDocumentFailure(exception))
            {
                recentRuns = [];
                CleaningAssistantRunHistorySummary =
                    "Private scan history is held until secure storage is restored. The original file was retained.";
                AddAudit("TAPAL", "Cleaning scan history held", exception.GetType().Name);
            }
            try
            {
                await RefreshCleaningOperationBatchProgressAsync(cancellationToken);
            }
            catch (Exception exception) when (IsPrivateDocumentFailure(exception))
            {
                CleaningOperationBatches.Clear();
                CleaningOperationBatchSummary =
                    "Private cleanup receipts are held until secure storage is restored. The original file was retained.";
                CleaningOperationReplaySummary = CleaningOperationBatchSummary;
                CleaningOperationReplayProgress = 0;
                IsCleaningOperationReplayProgressVisible = false;
                IsCleaningReplayCancellationAvailable = false;
                IsCleaningReplayPauseAvailable = false;
                IsCleaningReplayResumeAvailable = false;
                AddAudit("TAPAL", "Cleaning receipts held", exception.GetType().Name);
            }

            try
            {
                var unsubscribeHistory = await cleaningUnsubscribeHistoryStore.ListRecentAsync(cancellationToken);
                CleaningUnsubscribeHistorySummary = BuildCleaningUnsubscribeHistorySummary(unsubscribeHistory);
            }
            catch (Exception exception) when (IsPrivateDocumentFailure(exception))
            {
                CleaningUnsubscribeHistorySummary =
                    "Private unsubscribe history is held until secure storage is restored. The original file was retained.";
                AddAudit("TAPAL", "Unsubscribe history held", exception.GetType().Name);
            }

            NotifyCleaningDecisionQueueChanged();
            StatusText = CleaningGroups.Count == 0 ? "No cleanup groups found" : "Cleaning Assistant ready";
            MacNativeAccessibilityBridge.TryRefreshForCurrentViewModel("Cleaning Assistant accessibility state refreshed");
        }
        finally
        {
            if (ReferenceEquals(activeCleaningAssistantScanCts, scanCts))
            {
                activeCleaningAssistantScanCts = null;
                IsCleaningAssistantScanRunning = false;
            }

            scanCts?.Dispose();
            cleaningAssistantLoadLock.Release();
        }
    }

    private static string BuildCleaningAssistantRunHistorySummary(
        IReadOnlyList<CleaningAssistantRunSnapshot> recentRuns)
    {
        if (recentRuns.Count == 0)
        {
            return "No persisted Cleaning Assistant scan yet.";
        }

        var latest = recentRuns[0];
        return $"Last saved scan {latest.GeneratedAtUtc.LocalDateTime:MMM d, HH:mm}: " +
               $"{latest.TotalScanned.ToString(CultureInfo.InvariantCulture)} message(s), " +
               $"{latest.GroupCount.ToString(CultureInfo.InvariantCulture)} group(s). " +
               $"{recentRuns.Count.ToString(CultureInfo.InvariantCulture)} run snapshot(s) retained locally.";
    }

    private async Task<(long Revision, IReadOnlyList<QueuedMailOperationSummary> Operations)> RefreshCleaningOperationBatchProgressAsync(
        CancellationToken cancellationToken, string? returnBatchId = null,
        Func<bool>? stillCurrent = null)
    {
        var revision = Interlocked.Increment(ref cleaningOperationProgressRequestRevision);
        bool Current() => revision == Volatile.Read(ref cleaningOperationProgressRequestRevision) &&
            !disposed && (stillCurrent?.Invoke() != false);
        var batches = await cleaningOperationBatchStore.ListRecentAsync(cancellationToken);
        var activeIntents = await cleaningOperationBatchStore.ListActiveIntentsAsync(cancellationToken);
        var activeIds = activeIntents.Select(intent => intent.Id).ToHashSet(StringComparer.Ordinal);
        var cards = new List<(CleaningOperationBatchRecord Batch, CleaningOperationProgress Progress)>(6);
        var latestProgress = CleaningOperationProgress.Empty;
        IReadOnlyList<QueuedMailOperationSummary> returnedOperations = [];
        var canCancel = false;
        var canPause = false;
        var canResume = false;
        var latestCurrentHeld=false;
        var nowUtc = DateTimeOffset.UtcNow;
        for (var index = 0; index < batches.Count; index++)
        {
            if (!Current()) return (revision, []);
            var batch = batches[index];
            var correlation = await ReadCleaningBatchOperationSummariesAsync(batch, cancellationToken, Current);
            if (!Current()) return (revision, []);
            var progress = (correlation.CurrentActionsProgress ?? CleaningOperationProgressCalculator.BuildFromSummaries(
                batch, correlation.Operations, nowUtc)) with
            {
                CorrelationComplete = correlation.Complete
            };
            if (index == 0)
            {
                latestProgress=progress;
                latestCurrentHeld=batch.CurrentActionsReceipt is not null &&
                    (!correlation.Complete || progress.CleanupHeld || progress.Unconfirmed!=0 || activeIds.Contains(batch.Id));
            }
            if (index < 6) cards.Add((batch, progress));
            if (returnBatchId is not null &&
                string.Equals(batch.Id, returnBatchId, StringComparison.Ordinal) && correlation.Complete)
                returnedOperations = correlation.Operations;
            if (correlation.Complete && !progress.CleanupHeld && progress.Unconfirmed == 0 && !activeIds.Contains(batch.Id))
            {
                // Each exact batch is evaluated before its bounded queue page is
                // released. Older actionable batches remain discoverable without
                // retaining every historical summary in one global array.
                canCancel |= HasCancellableCleaningReplay([batch], correlation.Operations);
                canPause |= HasPausableCleaningReplay([batch], correlation.Operations);
                canResume |= HasResumableCleaningReplay([batch], correlation.Operations);
            }
        }
        if (!Current()) return (revision, []);
        if(cleaningSyncControlDebt is not null || latestCurrentHeld)canCancel=canPause=canResume=false;
        RefreshCleaningOperationBatchCards(cards, stillCurrent is null ? null : Current);
        if (!Current()) return (revision, []);
        var heldMoveCount = activeIntents.Count(intent =>
            string.Equals(intent.ActionKey, "move", StringComparison.Ordinal) &&
            intent.Items.Count > 0 && intent.SenderAddresses.Count == 0 &&
            intent.Items.All(item => item.ExactMoveScopeVersion is 2 or 3));
        var activeDetail = heldMoveCount == 0 ? string.Empty :
            $" {heldMoveCount.ToString(CultureInfo.InvariantCulture)} earlier Cleaning Move intent(s) remain held for review; Tapal will not replay them automatically.";
        var heldCurrentCount = activeIntents.Count(intent => intent.CurrentActionsPlan is not null);
        if (heldCurrentCount > 0)
            activeDetail += $" {heldCurrentCount.ToString(CultureInfo.InvariantCulture)} current mail-action intent(s) remain held; their known results and exact IDs are retained for review.";
        var batchSummary = BuildCleaningOperationBatchSummary(batches, latestProgress) + activeDetail;
        if (stillCurrent is null) CleaningOperationBatchSummary = batchSummary;
        else if (!PublishCleaningBatchSummary(batchSummary, Current)) return (revision, []);
        if (!Current()) return (revision, []);
        var replaySummary = latestProgress.Detail +
            (batches.FirstOrDefault()?.CleanupHeld == true
                ? " Original resource cleanup needs review; saved local acknowledgements remain recorded."
                : string.Empty) + activeDetail;
        if (stillCurrent is null) CleaningOperationReplaySummary = replaySummary;
        else if (!PublishCleaningReplaySummary(replaySummary, Current)) return (revision, []);
        if (!Current()) return (revision, []);
        if (stillCurrent is null) CleaningOperationReplayProgress = latestProgress.ProgressValue;
        else if (!PublishCleaningReplayProgress(latestProgress.ProgressValue, Current)) return (revision, []);
        if (!Current()) return (revision, []);
        if (stillCurrent is null) IsCleaningOperationReplayProgressVisible = latestProgress.IsVisible;
        else if (!PublishCleaningReplayVisible(latestProgress.IsVisible, Current)) return (revision, []);
        if (!Current()) return (revision, []);
        if (stillCurrent is null) IsCleaningReplayCancellationAvailable = canCancel;
        else if (!PublishCleaningReplayCanCancel(canCancel, Current)) return (revision, []);
        if (!Current()) return (revision, []);
        if (stillCurrent is null) IsCleaningReplayPauseAvailable = canPause;
        else if (!PublishCleaningReplayCanPause(canPause, Current)) return (revision, []);
        if (!Current()) return (revision, []);
        if (stillCurrent is null) IsCleaningReplayResumeAvailable = canResume;
        else if (!PublishCleaningReplayCanResume(canResume, Current)) return (revision, []);
        return Current() ? (revision, returnedOperations) : (revision, []);
    }

    private sealed record CleaningBatchCorrelation(
        bool Complete, IReadOnlyList<QueuedMailOperationSummary> Operations)
    {
        internal CleaningOperationProgress? CurrentActionsProgress { get; init; }
        // Current outcome alerts still require their own exact qualification.
        // Fresh descriptive Data and queue-control status are not that authority.
        internal bool NotificationsQualified { get; init; } = true;
        internal IReadOnlyList<MailSubscriptionReplayControlSource> CurrentReplaySources { get; init; } = [];
        internal OriginalMailingListCleaningScope? CurrentSourceScope { get; init; }
        internal string? CurrentDatabaseEpoch { get; init; }
        internal int RecordedAttentionCount { get; init; }
    }

    private static IEnumerable<CleaningOperationBatchItem> CleaningReplayMoveItems(CleaningOperationBatchRecord batch) =>
        batch.CurrentActionsReceipt is { } current
            ? current.Rows.Where(row => row.Move is not null).Select(row => row.Move!) : batch.Items;

    private static IEnumerable<string> CleaningReplayQueueIds(CleaningOperationBatchRecord batch)
    {
        if(batch.CurrentActionsReceipt is { } current)
        {
            foreach(var row in current.Rows)
            {
                if(row.Read?.OriginalWitness is { } read && row.Read.QueueOperationId==read.QueueOperationId)yield return read.QueueOperationId;
                if(row.Move?.OriginalReplayWitness is { } move && row.Move.QueueOperationId==move.QueueOperationId)yield return move.QueueOperationId;
            }
        }
        else foreach(var item in batch.Items)
            if(item.State==CleaningOperationItemState.QueuedForProviderReplay && item.OriginalReplayWitness is { } witness && item.QueueOperationId==witness.QueueOperationId)
                yield return witness.QueueOperationId;
    }

    private static CleaningBatchCorrelation UnavailableCurrentCleaningCorrelation(CleaningOperationBatchRecord fileBatch) => new(false,[])
    {
        CurrentActionsProgress=CleaningOperationProgressCalculator.BuildFromSummaries(fileBatch,[],DateTimeOffset.UtcNow)
            with {CorrelationComplete=false},NotificationsQualified=false
    };

    private async Task<CleaningBatchCorrelation> ReadCurrentCleaningBatchCorrelationAsync(
        CleaningOperationBatchRecord fileBatch,CancellationToken token,Func<bool>? stillCurrent)
    {
        CleaningBatchCorrelation Unavailable() => UnavailableCurrentCleaningCorrelation(fileBatch);
        if(localStore is not IOriginalMailSubscriptionCurrentActionsStore currentStore ||
            !OriginalCleaningBatchPolicy.IsValidCurrentActionsBatch(fileBatch))return Unavailable();
        var file=fileBatch.CurrentActionsReceipt!;
        CurrentActionProgressSnapshot progressSource;
        MailSubscriptionReplayControlSource[] controls;
        try
        {
            // Original native read admits/joins one child. Reduce to primitive
            // presentation values and immutable typed witness references BEFORE
            // any following queue-page await; no whole active graph is retained.
            var actual=await currentStore.ReadOriginalMailingListCurrentActionBatchAsync(file.Link.CohortId,fileBatch.Id,token);
            if(actual.Phase!=MailCleaningCohortBatchPhase.Settled || actual.Receipt is not { } receipt ||
                !actual.FilePublicationKnown || !actual.FileRetirementKnown || !actual.PhysicalSettlementKnown ||
                actual.Link.BatchId!=fileBatch.Id || !MailSubscriptionCurrentActionsFormat.SameLink(actual.Link,file.Link))return Unavailable();
            OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(actual.Intent,fileBatch);
            OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(actual.Intent,receipt);
            OriginalCleaningBatchPolicy.RequireMonotonicCurrentActionsReceipt(fileBatch,receipt);
            progressSource=CleaningOperationProgressCalculator.CaptureCurrentActionProgress(receipt);
            controls=new MailSubscriptionReplayControlSource[receipt.CurrentActionsReceipt!.Rows.Count];
            for(var at=0;at<controls.Length;at++)
            {
                var row=receipt.CurrentActionsReceipt.Rows[at];var old=file.Rows[at];
                controls[at]=new(actual.Link,row.Ordinal,actual.Intent.CurrentActionsPlan!.SourceDatabaseEpoch,
                    old.Read?.OriginalWitness ?? row.Read?.OriginalWitness,old.Move?.OriginalReplayWitness ?? row.Move?.OriginalReplayWitness);
            }
        }
        catch(OperationCanceledException){throw;}
        catch(Exception error) when(error is not OutOfMemoryException){return Unavailable();}
        if(stillCurrent?.Invoke()==false)return Unavailable();
        var observed=new List<QueuedMailOperationSummary>(controls.Length*2);
        var complete=true;
        foreach(var page in controls.Chunk(128/2))
        {
            token.ThrowIfCancellationRequested();if(stillCurrent?.Invoke()==false)return Unavailable();
            IReadOnlyList<MailSubscriptionReplayRowSummary> summaries;
            try{summaries=await localStore.ReadExactOriginalSubscriptionReplaySummaryPageAsync(page,token);}
            catch(OperationCanceledException){throw;}
            catch(Exception error) when(error is not OutOfMemoryException){return Unavailable();}
            if(stillCurrent?.Invoke()==false)return Unavailable();
            if(summaries.Count!=page.Length)return Unavailable();
            for(var at=0;at<page.Length;at++)
            {
                var row=summaries[at];var expected=file.Rows.Single(value=>value.Ordinal==page[at].Ordinal);
                if(row.Ordinal!=expected.Ordinal || row.MessageId!=expected.MessageId){complete=false;continue;}
                foreach(var leg in new[]{row.Read,row.Move})
                {
                    if(leg is null)continue;
                    if(!leg.ExactOriginalMatched){complete=false;continue;}
                    if(leg.HasQueuedOperation)
                    {if(leg.Operation is { } operation)observed.Add(operation);else complete=false;}
                }
            }
        }
        var progress=CleaningOperationProgressCalculator.BuildCurrentActionProgress(progressSource,observed,DateTimeOffset.UtcNow,
            receiptObserved:true,exactReadSummaries:true) with {CorrelationComplete=complete};
        return new(complete,observed) {CurrentActionsProgress=progress,CurrentReplaySources=controls,NotificationsQualified=false};
    }

    private async Task<CleaningBatchCorrelation> ReadCurrentRecordedResultCorrelationAsync(
        CleaningOperationBatchRecord fileBatch,CancellationToken token,Func<Task<bool>>? stillCurrent)
    {
        CleaningBatchCorrelation Unavailable() => UnavailableCurrentCleaningCorrelation(fileBatch);
        if(stillCurrent is null || localStore is not IOriginalMailSubscriptionCurrentActionsStore store ||
            !OriginalCleaningBatchPolicy.IsValidCurrentActionsBatch(fileBatch))return Unavailable();
        try
        {
            // One original native snapshot owns the complete child and all its
            // descriptive leg observations. It supplies no replay-control source.
            var snapshot=await store.ReadOriginalMailingListCurrentActionRecordedSnapshotAsync(
                fileBatch.CurrentActionsReceipt!.Link.CohortId,fileBatch.Id,token);
            if(!await stillCurrent() || !snapshot.CompleteRecordedSet ||
                snapshot.Purpose!=MailSubscriptionRecordedObservationPurpose.RecordedResults)return Unavailable();
            var child=snapshot.Child;
            if(child.Phase is not (MailCleaningCohortBatchPhase.Held or MailCleaningCohortBatchPhase.Settling or MailCleaningCohortBatchPhase.Settled) ||
                !child.FilePublicationKnown || child.Receipt is not { } receipt ||
                child.Link.BatchId!=fileBatch.Id || !MailSubscriptionCurrentActionsFormat.SameLink(child.Link,fileBatch.CurrentActionsReceipt.Link))
                return Unavailable();
            OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(child.Intent,fileBatch);
            OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(child.Intent,receipt);
            OriginalCleaningBatchPolicy.RequireMonotonicCurrentActionsReceipt(fileBatch,receipt);
            var plan=child.Intent.CurrentActionsPlan!;var current=receipt.CurrentActionsReceipt!;
            var scope=plan.Scope;
            if(snapshot.ObservedDatabaseEpoch!=plan.SourceDatabaseEpoch || snapshot.Rows.Count!=current.Rows.Count ||
                fileBatch.SourceAccountIds is not {Count:1} || fileBatch.SourceAccountIds[0]!=scope.AccountId ||
                current.Rows.Any(row=>row.AccountId!=scope.AccountId))return Unavailable();
            var operations=new List<QueuedMailOperationSummary>(current.Rows.Count*2);
            var negativeRows=0;
            for(var at=0;at<current.Rows.Count;at++)
            {
                token.ThrowIfCancellationRequested();
                var observed=snapshot.Rows[at];var row=current.Rows[at];var intent=plan.Rows[at];
                if(!observed.SourceSnapshotMatched || observed.Ordinal!=row.Ordinal || observed.MessageId!=row.MessageId ||
                    MailSubscriptionCurrentActionsFormat.HasRead(current.Link.Actions)!=(observed.Read is not null) ||
                    MailSubscriptionCurrentActionsFormat.HasMove(current.Link.Actions)!=(observed.Move is not null))return Unavailable();
                var negative=false;
                bool Leg(MailSubscriptionRecordedLegObservation? leg,MailSubscriptionCurrentActionLeg expected,
                    string? queueId,string? plannedId,string? kind)
                {
                    if(leg is null)return true;
                    if(leg.Leg!=expected)return false;
                    negative|=leg.KnownNegative;
                    switch(leg.QueueObservation)
                    {
                        case MailSubscriptionRecordedQueueObservation.ExactQueued:
                            var original=queueId ?? (leg.KnownNegative?plannedId:null);
                            if(original is null || leg.OriginalQueueOperationId!=original || leg.Operation is not { } operation ||
                                operation.Id!=original || operation.AccountId!=scope.AccountId || operation.MessageId!=row.MessageId ||
                                operation.Kind.ToString()!=kind || !operation.IdentityAvailable)return false;
                            operations.Add(operation);return true;
                        case MailSubscriptionRecordedQueueObservation.KnownNotQueued:
                            return queueId is null && leg.OriginalQueueOperationId is null && leg.Operation is null;
                        case MailSubscriptionRecordedQueueObservation.KnownNegativeQueueUnknown:
                            return leg.KnownNegative && leg.Operation is null &&
                                (leg.OriginalQueueOperationId is null || leg.OriginalQueueOperationId==(queueId ?? plannedId));
                        default:return false;
                    }
                }
                if(!Leg(observed.Read,MailSubscriptionCurrentActionLeg.Read,row.Read?.QueueOperationId,
                        intent.Read?.OperationId,nameof(MessageOperationKind.MarkRead)) ||
                    !Leg(observed.Move,MailSubscriptionCurrentActionLeg.Move,row.Move?.QueueOperationId,
                        intent.MoveOperationId,row.Move?.OperationKind))return Unavailable();
                if(negative)negativeRows++;
            }
            var progress=CleaningOperationProgressCalculator.BuildCurrentActionProgress(
                CleaningOperationProgressCalculator.CaptureCurrentActionProgress(receipt),operations,DateTimeOffset.UtcNow,
                receiptObserved:true,exactReadSummaries:true);
            if(!await stillCurrent())return Unavailable();
            return new(true,operations)
            {
                CurrentActionsProgress=progress,CurrentSourceScope=scope,CurrentDatabaseEpoch=snapshot.ObservedDatabaseEpoch,
                RecordedAttentionCount=Math.Max(negativeRows,snapshot.RecordingSettlementHeld?1:0),
                NotificationsQualified=cleaningSyncControlDebt is null
            };
        }
        catch(OperationCanceledException){throw;}
        catch(Exception error) when(error is not OutOfMemoryException){return Unavailable();}
    }

    private async Task<CleaningBatchCorrelation> ReadCleaningBatchOperationSummariesAsync(
        CleaningOperationBatchRecord batch, CancellationToken cancellationToken,
        Func<bool>? stillCurrent = null, bool recordedResults = false,
        Func<Task<bool>>? recordedResultsStillCurrent = null)
    {
        if (batch.CurrentActionsReceipt is not null && recordedResults)
            return await ReadCurrentRecordedResultCorrelationAsync(batch,cancellationToken,recordedResultsStillCurrent);
        if (batch.CurrentActionsReceipt is not null)
            return await ReadCurrentCleaningBatchCorrelationAsync(batch,cancellationToken,stillCurrent);
        return await ReadCleaningMoveBatchOperationSummariesAsync(batch,cancellationToken,stillCurrent);
    }

    private async Task<CleaningBatchCorrelation> ReadCleaningMoveBatchOperationSummariesAsync(
        CleaningOperationBatchRecord batch, CancellationToken cancellationToken, Func<bool>? stillCurrent)
    {
        // The encrypted history is capped at 50 batches and each admitted
        // cohort at 10,000 rows. Correlate one immutable batch at a time in
        // 128-witness pages. No global 512-witness/1 MiB prefix can erase
        // unrelated cards or create a false terminal notification.
        if ((batch.CurrentActionsReceipt?.Rows.Count ?? batch.Items.Count) > CleaningOperationBatchStore.MaxActiveScopeEntries)
            return new CleaningBatchCorrelation(false, []);
        var witnesses = new Dictionary<string, OriginalCleaningReplayWitness>(StringComparer.Ordinal);
        foreach (var item in CleaningReplayMoveItems(batch))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stillCurrent is not null && !stillCurrent())
                return new CleaningBatchCorrelation(false, []);
            if (item.State != CleaningOperationItemState.QueuedForProviderReplay ||
                item.OriginalReplayWitness is not { } witness ||
                !string.Equals(item.QueueOperationId, witness.QueueOperationId, StringComparison.Ordinal))
                continue; // Legacy receipts remain readable but nonactionable.
            if (string.IsNullOrWhiteSpace(witness.QueueOperationId) || witness.QueueOperationId.Length > 2_048 ||
                witnesses.TryGetValue(witness.QueueOperationId, out var earlier) && !Equals(earlier, witness))
                return new CleaningBatchCorrelation(false, []);
            witnesses[witness.QueueOperationId] = witness;
        }
        var observed = new List<QueuedMailOperationSummary>(witnesses.Count);
        foreach (var page in witnesses.Values.Chunk(128))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stillCurrent is not null && !stillCurrent())
                return new CleaningBatchCorrelation(false, []);
            var summaries = await localStore.ReadExactCleaningReplaySummaryPageAsync(page, cancellationToken);
            if (summaries.Count != page.Length)
                return new CleaningBatchCorrelation(false, []);
            foreach (var summary in summaries)
                if (summary is not null) observed.Add(summary);
        }
        return new CleaningBatchCorrelation(true, observed);
    }

    private async Task<(CleaningOperationBatchRecord? Batch, IReadOnlyDictionary<string, QueuedMailOperationSummary> Eligible,
        IReadOnlyList<MailSubscriptionReplayControlSource> Sources)>
        FindLatestCleaningReplayActionAsync(
            IReadOnlyList<CleaningOperationBatchRecord> batches,
            IReadOnlySet<string> activeIds,
            Func<QueuedMailOperationSummary, bool> eligible,
            CancellationToken cancellationToken,
            Func<bool> stillCurrent)
    {
        if(cleaningSyncControlDebt is not null)return(null,new Dictionary<string,QueuedMailOperationSummary>(StringComparer.Ordinal),[]);
        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!stillCurrent()) break;
            if (activeIds.Contains(batch.Id) || batch.CleanupHeld || batch.UnconfirmedCount != 0)
            {
                if(ReferenceEquals(batch,batches[0]) && batch.CurrentActionsReceipt is not null)break;
                continue;
            }
            var correlation = await ReadCleaningBatchOperationSummariesAsync(
                batch, cancellationToken, stillCurrent);
            if (!stillCurrent()) break;
            if (!correlation.Complete || correlation.CurrentActionsProgress is { CleanupHeld: true } or { Unconfirmed: > 0 })
            {
                if(ReferenceEquals(batch,batches[0]) && batch.CurrentActionsReceipt is not null)break;
                continue;
            }
            var matching = correlation.Operations.Where(eligible)
                .ToDictionary(operation => operation.Id, StringComparer.Ordinal);
            if(CleaningReplayQueueIds(batch).Any(matching.ContainsKey))
                return(batch,matching,correlation.CurrentReplaySources);
        }
        return (null,new Dictionary<string,QueuedMailOperationSummary>(StringComparer.Ordinal),[]);
    }

    private void RefreshCleaningOperationBatchCards(
        IReadOnlyList<(CleaningOperationBatchRecord Batch, CleaningOperationProgress Progress)> cards,
        Func<bool>? stillCurrent = null)
    {
        bool Current() => stillCurrent?.Invoke() != false;
        if (!Current()) return;
        CleaningOperationBatches.Clear();
        foreach (var (batch, progress) in cards)
        {
            if (!Current()) return;
            CleaningOperationBatches.Add(BuildCleaningOperationBatchCard(batch, progress));
        }
        if (!Current()) return;
        OnPropertyChanged(nameof(HasCleaningOperationBatches));
        if (!Current()) return;
        OnPropertyChanged(nameof(CleaningReplayCancellationUnavailableDetail));
        if (!Current()) return;
        NotifyCleaningDashboardChanged(stillCurrent);
    }

    private Task<OriginalCleaningReplayTransitionResult> ChangeCleaningReplayAsync(
        OriginalCleaningReplayWitness witness,OriginalCleaningReplayTransition transition) =>
        WithCleaningReplayAdmissionAsync(witness.Writer,
            detail=>new OriginalCleaningReplayTransitionResult(MessageMoveEffectDisposition.NoEffect,witness.QueueOperationId,false,detail),
            admission=>commandService.ChangeOriginalCleaningReplayWithEffectAsync(new(witness,transition),admission,CancellationToken.None),
            (result,error)=>result with {CleanupHeld=true,ReviewDetail="The selected writer retirement needs review: "+error.GetType().Name});

    private Task<MailSubscriptionReplayRowTransitionResult> ChangeCurrentCleaningReplayAsync(
        MailSubscriptionReplayControlSource source,OriginalCleaningReplayTransition transition)
    {
        var writer=source.ReadWitness?.Writer ?? source.MoveWitness?.Writer;
        MailSubscriptionReplayRowTransitionResult Refusal(string detail) => new(source.Ordinal,
            source.ReadWitness?.Source.MessageId ?? source.MoveWitness?.MessageId ?? string.Empty,transition,
            MailSubscriptionCurrentActionsFormat.HasRead(source.Link.Actions)?new(MailSubscriptionCurrentActionLeg.Read,
                source.ReadWitness?.QueueOperationId,MailSubscriptionReplayControlOutcome.Held,null,false,detail):null,
            MailSubscriptionCurrentActionsFormat.HasMove(source.Link.Actions)?new(MailSubscriptionCurrentActionLeg.Move,
                source.MoveWitness?.QueueOperationId,MailSubscriptionReplayControlOutcome.Held,null,false,detail):null);
        if(writer is null)return Task.FromResult(Refusal("No exact queued sync witness is available."));
        return WithCleaningReplayAdmissionAsync(writer,Refusal,
            admission=>commandService.ChangeOriginalSubscriptionReplayWithEffectAsync(new(source,transition),admission,CancellationToken.None),
            (result,error)=>result with {CleanupHeld=true,
                Read=result.Read is { } read?read with {CleanupHeld=true}:null,
                Move=result.Move is { } move?move with {CleanupHeld=true}:null});
    }

    // ONE original selected-writer/body/full-retirement owner for both purposes.
    private async Task<T> WithCleaningReplayAdmissionAsync<T>(QueueCreationIdentity writer,Func<string,T> refuse,
        Func<IQueueCreationIdentityAdmission,Task<T>> body,Func<T,Exception,T> held) where T:class
    {
        if(!CanContinueCleaningOwnedWork())return refuse("The original Cleaning owner is closing; no new queue change started.");
        var selection=await accountConfigurationStore.CaptureCurrentSelectionAsync(writer.AccountId,CancellationToken.None);
        if(!CanContinueCleaningOwnedWork())return refuse("The original Cleaning owner is closing; no new queue change started.");
        if(selection.Identity!=writer)return refuse("The original selected writer changed; no replay state was changed.");
        var admission=await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(selection,CancellationToken.None);
        T? result=null;Exception? first=null;
        try
        {
            result=!CanContinueCleaningOwnedWork()?refuse("The original Cleaning owner is closing; no new queue change started."):
                admission.Identity!=writer?refuse("The original selected writer changed at admission."):await body(admission);
        }
        catch(Exception error) when(error is not OutOfMemoryException){first=error;}
        Exception? cleanup=null;
        try{await admission.DisposeAsync();}catch(Exception error) when(error is not OutOfMemoryException){cleanup=error;}
        if(first is not null)
        {
            if(cleanup is not null)throw new AggregateException(first,cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
        if(result is null)throw new InvalidOperationException("The original queue transition returned no typed result.");
        return cleanup is null?result:held(result,cleanup);
    }

    private sealed record CleaningReplayControlTarget(OriginalCleaningReplayWitness? Legacy,MailSubscriptionReplayControlSource? Current);
    private static IEnumerable<CleaningReplayControlTarget> CleaningReplayControlTargets(CleaningOperationBatchRecord batch,
        IReadOnlyDictionary<string,QueuedMailOperationSummary> eligible,IReadOnlyList<MailSubscriptionReplayControlSource> sources)
    {
        if(batch.CurrentActionsReceipt is not null)
        {
            foreach(var source in sources)
                if(source.ReadWitness is { } read && eligible.ContainsKey(read.QueueOperationId) ||
                   source.MoveWitness is { } move && eligible.ContainsKey(move.QueueOperationId))yield return new(null,source);
        }
        else
        {
            foreach(var witness in batch.Items.Where(item=>item.State==CleaningOperationItemState.QueuedForProviderReplay)
                .Select(item=>item.OriginalReplayWitness).Where(value=>value is not null && eligible.ContainsKey(value.QueueOperationId))
                .DistinctBy(value=>value!.QueueOperationId,StringComparer.Ordinal))yield return new(witness!,null);
        }
    }

    private sealed class CleaningSyncControlCounts
    {
        internal int Messages,Read,Move,Terminal,NotQueued,Processing,Unchanged,Held,Unconfirmed;
        private readonly MailSubscriptionCurrentActions actions;
        internal CleaningSyncControlCounts(MailSubscriptionCurrentActions selected)=>actions=selected;
        internal bool Cleanup;
        internal void Observe(MailSubscriptionReplayRowTransitionResult row)
        {
            var changed=false;Cleanup|=row.CleanupHeld;
            void Leg(MailSubscriptionReplayLegTransitionResult? leg)
            {
                if(leg is null)return;Cleanup|=leg.CleanupHeld;
                switch(leg.Outcome)
                {
                    case MailSubscriptionReplayControlOutcome.Changed:
                        changed=true;if(leg.Leg==MailSubscriptionCurrentActionLeg.Read)Read++;else Move++;break;
                    case MailSubscriptionReplayControlOutcome.Terminal:Terminal++;break;
                    case MailSubscriptionReplayControlOutcome.NotQueued:NotQueued++;break;
                    case MailSubscriptionReplayControlOutcome.Unchanged:Unchanged++;break;
                    case MailSubscriptionReplayControlOutcome.Processing:Processing++;break;
                    case MailSubscriptionReplayControlOutcome.Held:Held++;break;
                    case MailSubscriptionReplayControlOutcome.Unconfirmed:Unconfirmed++;break;
                }
            }
            Leg(row.Read);Leg(row.Move);if(changed)Messages++;
        }
        internal string Describe(OriginalCleaningReplayTransition transition) =>
            $"Sync {transition.ToString().ToLowerInvariant()}: {Messages.ToString(CultureInfo.InvariantCulture)} messages" +
            (MailSubscriptionCurrentActionsFormat.HasRead(actions)?$" · Read {Read.ToString(CultureInfo.InvariantCulture)}":string.Empty) +
            (MailSubscriptionCurrentActionsFormat.HasMove(actions)?$" · Move {Move.ToString(CultureInfo.InvariantCulture)}":string.Empty) + ". " +
            $"{Terminal.ToString(CultureInfo.InvariantCulture)} sync items already ended; {NotQueued.ToString(CultureInfo.InvariantCulture)} were not queued; " +
            $"{Processing.ToString(CultureInfo.InvariantCulture)} already started; {Unchanged.ToString(CultureInfo.InvariantCulture)} unchanged; " +
            $"{(Held+Unconfirmed).ToString(CultureInfo.InvariantCulture)} need review. " +
            (Cleanup?"Some work still needs attention. Review the saved results before another sync control. ":string.Empty) +
            "Saved mail changes are kept.";
    }

    // Negative custody from an actual returned control. Metadata refresh is not
    // proof that the original failed resource/issuer owner retired successfully.
    private MailSubscriptionReplayRowTransitionResult? cleaningSyncControlDebt;
    private CleaningSyncControlCounts? cleaningSyncControlLastCounts;
    private void HoldCleaningSyncControlDebt(MailSubscriptionReplayRowTransitionResult actual,CleaningSyncControlCounts counts,
        CleaningOwnedFollowup owner)
    {
        cleaningSyncControlDebt=actual;cleaningSyncControlLastCounts=counts;
        if(!owner.IsCurrent)return;
        if(!PublishCleaningReplayCanCancel(false,()=>owner.IsCurrent))return;
        if(!PublishCleaningReplayCanPause(false,()=>owner.IsCurrent))return;
        if(!PublishCleaningReplayCanResume(false,()=>owner.IsCurrent))return;
        if(owner.IsCurrent)OnPropertyChanged(nameof(CleaningReplayCancellationUnavailableDetail));
    }

    private static bool HasCancellableCleaningReplay(
        IReadOnlyList<CleaningOperationBatchRecord> batches,
        IReadOnlyList<QueuedMailOperationSummary> pendingOperations)
    {
        var cancellableIds = pendingOperations
            .Where(IsCancellableCleaningOperation)
            .Select(operation => operation.Id)
            .ToHashSet(StringComparer.Ordinal);
        return batches.Any(batch => !batch.CleanupHeld && batch.UnconfirmedCount == 0 &&
            CleaningReplayQueueIds(batch).Any(cancellableIds.Contains));
    }

    private static bool HasPausableCleaningReplay(
        IReadOnlyList<CleaningOperationBatchRecord> batches,
        IReadOnlyList<QueuedMailOperationSummary> pendingOperations)
    {
        var pausableIds = pendingOperations
            .Where(IsPausableCleaningOperation)
            .Select(operation => operation.Id)
            .ToHashSet(StringComparer.Ordinal);
        return batches.Any(batch => !batch.CleanupHeld && batch.UnconfirmedCount == 0 &&
            CleaningReplayQueueIds(batch).Any(pausableIds.Contains));
    }

    private static bool HasResumableCleaningReplay(
        IReadOnlyList<CleaningOperationBatchRecord> batches,
        IReadOnlyList<QueuedMailOperationSummary> pendingOperations)
    {
        var pausedIds = pendingOperations
            .Where(operation => operation.QueueStatus == "paused" && operation.IsPaused && operation.IdentityAvailable)
            .Select(operation => operation.Id)
            .ToHashSet(StringComparer.Ordinal);
        return batches.Any(batch => !batch.CleanupHeld && batch.UnconfirmedCount == 0 &&
            CleaningReplayQueueIds(batch).Any(pausedIds.Contains));
    }

    private static bool IsPausableCleaningOperation(QueuedMailOperationSummary operation) =>
        operation.IdentityAvailable &&
        operation.QueueStatus == "pending" &&
        !operation.IsAwaitingUndoWindow &&
        !operation.IsPaused &&
        !operation.HasConflict &&
        !operation.RequiresReview &&
        (operation.ReplayLeaseExpiresAt is null || operation.ReplayLeaseExpiresAt <= DateTimeOffset.UtcNow);

    private static bool IsCancellableCleaningOperation(QueuedMailOperationSummary operation) =>
        operation.IdentityAvailable &&
        operation.QueueStatus is ("pending" or "paused") &&
        !operation.IsAwaitingUndoWindow &&
        !operation.HasConflict &&
        !operation.RequiresReview &&
        (operation.ReplayLeaseExpiresAt is null || operation.ReplayLeaseExpiresAt <= DateTimeOffset.UtcNow);

    private CleaningOperationBatchViewModel BuildCleaningOperationBatchCard(
        CleaningOperationBatchRecord batch,
        CleaningOperationProgress progress)
    {
        var title = $"{batch.ActionLabel}: {batch.GroupTitle}";
        var timeLabel = $"{(batch.CurrentActionsReceipt is null ? "Completed" : "Result saved")} {batch.CompletedAtUtc.LocalDateTime:MMM d, HH:mm}";
        var completionLabel = batch.CurrentActionsReceipt is null ? "completed" : "locally acknowledged";
        var countLabel =
            $"{batch.RequestedCount.ToString(CultureInfo.InvariantCulture)} requested; " +
            $"{batch.CompletedCount.ToString(CultureInfo.InvariantCulture)} {completionLabel}; " +
            $"{batch.SkippedCount.ToString(CultureInfo.InvariantCulture)} skipped; " +
            $"{batch.FailedCount.ToString(CultureInfo.InvariantCulture)} failed." +
            (batch.UnconfirmedCount > 0
                ? $" {batch.UnconfirmedCount.ToString(CultureInfo.InvariantCulture)} effect(s) unconfirmed."
                : string.Empty) +
            (batch.CleanupHeld
                ? " Resource cleanup needs review; saved local acknowledgements remain recorded."
                : string.Empty);
        var replayLabel = progress.UsesCurrentActionRows ? progress.CurrentActionDetail : progress.IsVisible
            ? $"{progress.ResolvedCount.ToString(CultureInfo.InvariantCulture)}/{progress.TotalItems.ToString(CultureInfo.InvariantCulture)} replay item(s) resolved; " +
              $"{progress.ProviderReady.ToString(CultureInfo.InvariantCulture)} ready, " +
              $"{progress.UserPaused.ToString(CultureInfo.InvariantCulture)} paused by you, " +
              $"{progress.ProviderPaused.ToString(CultureInfo.InvariantCulture)} paused, " +
              $"{progress.ProviderConflicts.ToString(CultureInfo.InvariantCulture)} conflict, " +
              $"{progress.ReviewCount.ToString(CultureInfo.InvariantCulture)} review, " +
              $"{progress.Skipped.ToString(CultureInfo.InvariantCulture)} skipped, " +
              $"{progress.Cancelled.ToString(CultureInfo.InvariantCulture)} cancelled." +
              (progress.Unconfirmed > 0
                  ? $" {progress.Unconfirmed.ToString(CultureInfo.InvariantCulture)} effect(s) unconfirmed."
                  : string.Empty)
            : "No provider replay items tracked.";
        var isWarning = progress.CleanupHeld || progress.UsesCurrentActionRows && !progress.CurrentActionReceiptObserved ||
            batch.State != CleaningOperationBatchState.Completed ||
            batch.FailedCount > 0 ||
            progress.AttentionCount > 0;
        var stateLabel = !progress.CorrelationComplete
            ? "Status unavailable"
            : progress.UsesCurrentActionRows
                ? progress.CleanupHeld || progress.ReviewCount > 0 ? "Needs review" : "Recorded outcomes"
            : progress.ProviderConflicts > 0
            ? "Conflict"
            : progress.ReviewCount > 0 || batch.CleanupHeld
                ? "Needs review"
                : progress.UserPaused > 0
                    ? "Paused by you"
                    : batch.State.ToString();

        return new CleaningOperationBatchViewModel(
            batch.Id,
            title,
            timeLabel,
            stateLabel,
            countLabel,
            replayLabel,
            progress.RecoveryLabel,
            progress.ProgressValue,
            progress.IsVisible,
            isWarning,
            BuildCleaningOperationItemPreview(batch));
    }

    private IReadOnlyList<string> BuildCleaningOperationItemPreview(CleaningOperationBatchRecord batch)
    {
        // The current row/leg summary is already in the card's replay detail.
        // Avoid repeating counts and control cautions in a second preview.
        if (batch.CurrentActionsReceipt is not null) return [];
        if (batch.Items.Count == 0)
        {
            return ["No per-message operation records were captured for this batch."];
        }

        var sourceOrder = batch.SourceAccountIds?.ToArray() ?? [];
        var groups = batch.Items
            .GroupBy(item => (item.AccountId, item.OperationKind, item.State))
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key.AccountId, StringComparer.Ordinal)
            .ThenBy(group => group.Key.OperationKind, StringComparer.Ordinal)
            .ThenBy(group => group.Key.State.ToString(), StringComparer.Ordinal)
            .ToArray();
        var shownGroups = groups.Take(4).ToArray();
        string AccountLabel(string id)
        {
            var account = Accounts.FirstOrDefault(item => !item.IsUnified &&
                string.Equals(item.Id, id, StringComparison.Ordinal));
            var ordinal = Array.IndexOf(sourceOrder, id);
            return account?.Name ?? (ordinal < 0 ? "Former account" :
                $"Former account {(ordinal + 1).ToString(CultureInfo.InvariantCulture)}");
        }
        var preview = shownGroups
            .Select(group =>
                $"{AccountLabel(group.Key.AccountId)}: {group.Count().ToString(CultureInfo.InvariantCulture)} {group.Key.OperationKind} item(s): {group.Key.State}")
            .ToList();

        var shown = shownGroups.Sum(group => group.Count());
        if (batch.Items.Count > shown)
        {
            preview.Add($"+{(batch.Items.Count - shown).ToString(CultureInfo.InvariantCulture)} more redacted item(s).");
        }
        if (batch.CleanupHeld)
            preview.Add("Resource cleanup needs review; saved item effects remain recorded.");

        // A protected-only account belongs to the approved cohort even when
        // it contributed no eligible effect row to the saved batch.
        var withoutEligibleRows = sourceOrder.Where(id =>
            !batch.Items.Any(item => string.Equals(item.AccountId, id, StringComparison.Ordinal)))
            .ToArray();
        var shownEmptyAccounts = Math.Min(withoutEligibleRows.Length, Math.Max(0, 4 - shownGroups.Length));
        for (var index = 0; index < shownEmptyAccounts; index++)
            preview.Add($"{AccountLabel(withoutEligibleRows[index])}: 0 eligible rows; no move.");
        if (withoutEligibleRows.Length > shownEmptyAccounts)
            preview.Add($"+{(withoutEligibleRows.Length - shownEmptyAccounts).ToString(CultureInfo.InvariantCulture)} more account(s) had no eligible rows.");

        return preview;
    }

    private static string BuildCleaningOperationBatchSummary(
        IReadOnlyList<CleaningOperationBatchRecord> batches,
        CleaningOperationProgress progress)
    {
        if (batches.Count == 0)
        {
            return "No Cleaning Assistant operation batches recorded yet.";
        }

        var latest = batches[0];
        var stateLabel = !progress.CorrelationComplete
            ? "Status unavailable"
            : progress.UsesCurrentActionRows
                ? progress.CleanupHeld || progress.ReviewCount > 0 ? "Needs review" : "Recorded outcomes"
            : progress.ProviderConflicts > 0
            ? "Conflict"
            : progress.ReviewCount > 0 || latest.CleanupHeld
                ? "Needs review"
                : latest.State.ToString();
        var completionLabel = latest.CurrentActionsReceipt is null ? "completed" : "locally acknowledged";
        return $"Last cleanup batch {latest.CompletedAtUtc.LocalDateTime:MMM d, HH:mm}: " +
               $"{latest.ActionLabel} for {latest.GroupTitle}; " +
               $"{latest.CompletedCount.ToString(CultureInfo.InvariantCulture)} {completionLabel}, " +
               $"{latest.SkippedCount.ToString(CultureInfo.InvariantCulture)} skipped, " +
               $"{latest.FailedCount.ToString(CultureInfo.InvariantCulture)} failed; " +
               (latest.UnconfirmedCount > 0
                   ? $"{latest.UnconfirmedCount.ToString(CultureInfo.InvariantCulture)} effect(s) unconfirmed; "
                   : string.Empty) +
               (latest.CleanupHeld
                   ? "resource cleanup needs review; saved local acknowledgements remain recorded; "
                   : string.Empty) +
               $"state {stateLabel}. {progress.ShortDetail} " +
               $"{batches.Count.ToString(CultureInfo.InvariantCulture)} batch(es) retained locally.";
    }

    private string CleaningAccountDisplayLabel(string accountId)
    {
        var account = Accounts.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, accountId, StringComparison.Ordinal));
        return account is null ? accountId : $"{account.Name} ({account.Address})";
    }

    private void ProjectCleaningPreferenceGroups(
        CleaningPreferenceDocument document,
        string? preferredGroupId = null)
    {
        var choices = document.Preferences.ToDictionary(
            choice => (choice.AccountId!, choice.GroupId));
        CleaningGroupPreference? ChoiceFor(CleaningGroupCandidate candidate, string sourceId)
        {
            if (candidate.AccountIds.Count != 1) return null;
            var accountId = candidate.AccountIds[0];
            choices.TryGetValue((accountId, sourceId), out var currentChoice);
            if (currentChoice?.Kind == CleaningGroupPreferenceKind.NeverSuggest)
                return currentChoice;
            var keep = currentChoice?.Kind == CleaningGroupPreferenceKind.Keep
                ? currentChoice : null;
            foreach (var legacyId in candidate.LegacyPreferenceGroupIds)
            {
                if (!choices.TryGetValue((accountId, legacyId), out var legacyChoice))
                    continue;
                if (legacyChoice.Kind == CleaningGroupPreferenceKind.NeverSuggest)
                    return legacyChoice;
                if (legacyChoice.Kind == CleaningGroupPreferenceKind.Keep)
                    keep ??= legacyChoice;
                // A previous remembered action never gains the new group's
                // scope. Unknown aliases remain in the original private file.
            }
            return keep ?? currentChoice;
        }

        CleaningGroups.Clear();
        foreach (var group in latestCleaningScanGroups)
        {
            var sourceGroupId = string.IsNullOrWhiteSpace(group.SourceGroupId)
                ? group.Id
                : group.SourceGroupId;
            var facetsWithChoices = group.AccountFacets
                .Where(facet => ChoiceFor(facet, sourceGroupId) is not null)
                .ToArray();
            if (group.AccountCount > 1 && facetsWithChoices.Length > 0)
            {
                // Once any account has a choice, each account gets its own
                // accurate counts, risk, samples and action target. Hiding one
                // never hides or mislabels another account's mail.
                foreach (var facet in group.AccountFacets)
                {
                    if (facet.AccountIds.Count != 1)
                        continue;
                    var facetChoice = ChoiceFor(facet, sourceGroupId);
                    if (facetChoice?.Kind != CleaningGroupPreferenceKind.NeverSuggest)
                        CleaningGroups.Add(new CleaningGroupViewModel(
                            facet, facetChoice, CleaningAccountDisplayLabel(facet.AccountIds[0])));
                }
                continue;
            }

            var choice = ChoiceFor(group, sourceGroupId);
            if (choice?.Kind != CleaningGroupPreferenceKind.NeverSuggest)
                CleaningGroups.Add(new CleaningGroupViewModel(
                    group, choice,
                    group.AccountIds.Count == 1
                        ? CleaningAccountDisplayLabel(group.AccountIds[0])
                        : null));
        }

        EnsureSelectedCleaningGroupIsVisible(preferredGroupId);
        NotifyCleaningDecisionQueueChanged();
    }

    private async Task LoadCleaningChoicesForSettingsAsync(CancellationToken cancellationToken)
    {
        try
        {
            UpdateCleaningPreferencePresentation(
                await cleaningPreferenceService.LoadAsync(cancellationToken));
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            CleaningSavedChoices = [];
            CleaningLegacyChoices = [];
            CleaningPreferenceSummary =
                "Private cleanup choices are held until secure storage is restored. The original file was retained.";
            AddAudit("TAPAL", "Cleaning preferences held", exception.GetType().Name);
        }
    }

    private void UpdateCleaningPreferencePresentation(CleaningPreferenceDocument document)
    {
        CleaningPreferenceSummary = BuildCleaningPreferenceSummary(document);
        CleaningSavedChoices = document.Preferences
            .OrderBy(choice => CleaningAccountDisplayLabel(choice.AccountId!), StringComparer.OrdinalIgnoreCase)
            .ThenBy(choice => choice.GroupTitle, StringComparer.OrdinalIgnoreCase)
            .Select(choice => new CleaningSavedChoiceViewModel(
                choice.AccountId!,
                choice.GroupId,
                $"{CleaningAccountDisplayLabel(choice.AccountId!)}: {choice.GroupTitle} — " +
                    (choice.Kind switch
                    {
                        CleaningGroupPreferenceKind.Keep => "Keep",
                        CleaningGroupPreferenceKind.NeverSuggest => "Never Suggest",
                        CleaningGroupPreferenceKind.AlwaysApplyAction =>
                            $"Remember {choice.ActionLabel}",
                        _ => "Saved choice"
                    })))
            .ToArray();
        CleaningLegacyChoices = (document.LegacyUnscopedPreferences ?? [])
            .Select(choice => new CleaningLegacyChoiceViewModel(
                $"Needs account review: {choice.GroupTitle} ({choice.Kind}). This earlier choice is inactive."))
            .ToArray();
    }

    private static string BuildCleaningPreferenceSummary(CleaningPreferenceDocument document)
    {
        if (document.LegacyBackupCleanupPending)
        {
            var currentCount = document.Preferences.Count;
            return currentCount == 0
                ? "An earlier encrypted cleanup recovery copy still needs removal. Use Clear All Saved Choices again."
                : $"{currentCount.ToString(CultureInfo.InvariantCulture)} current cleanup choice(s) are saved, but an earlier encrypted recovery copy still needs removal. Clear All Saved Choices will also remove these current choices.";
        }

        var legacyCount = document.LegacyUnscopedPreferences?.Count ?? 0;
        if (document.Preferences.Count == 0)
        {
            return legacyCount == 0
                ? "No Cleaning Assistant preferences saved yet."
                : $"{legacyCount.ToString(CultureInfo.InvariantCulture)} earlier cleanup choice(s) need account review. They are retained but inactive; Clear All Saved Choices forgets them.";
        }

        var hidden = document.Preferences.Count(preference => preference.Kind == CleaningGroupPreferenceKind.NeverSuggest);
        var remembered = document.Preferences.Count(preference => preference.Kind == CleaningGroupPreferenceKind.AlwaysApplyAction);
        var kept = document.Preferences.Count(preference => preference.Kind == CleaningGroupPreferenceKind.Keep);
        return $"{document.Preferences.Count.ToString(CultureInfo.InvariantCulture)} Cleaning Assistant preference(s): " +
               $"{hidden.ToString(CultureInfo.InvariantCulture)} hidden, " +
               $"{remembered.ToString(CultureInfo.InvariantCulture)} remembered action(s), " +
               $"{kept.ToString(CultureInfo.InvariantCulture)} kept group(s); " +
               $"{legacyCount.ToString(CultureInfo.InvariantCulture)} earlier unscoped choice(s) retained but inactive.";
    }

    private static string BuildCleaningUnsubscribeHistorySummary(
        IReadOnlyList<CleaningUnsubscribeHistoryItem> history)
    {
        if (history.Count == 0)
        {
            return "No unsubscribe actions recorded yet.";
        }

        var latest = history[0];
        return $"Last unsubscribe action {latest.OccurredAtUtc.LocalDateTime:MMM d, HH:mm}: " +
               $"{latest.State} via {latest.Method} for {latest.GroupTitle}. " +
               $"{history.Count.ToString(CultureInfo.InvariantCulture)} event(s) retained locally.";
    }

    private string BuildCleaningDecisionQueueSummary()
    {
        if (CleaningGroups.Count == 0)
        {
            return "Scan mail to build a cleanup decision queue.";
        }

        var visible = VisibleCleaningGroups;
        var messageCount = visible.Sum(group => group.Count);
        var totalMessageCount = CleaningGroups.Sum(group => group.Count);
        if (string.Equals(SelectedCleaningGroupFilter.Id, "all", StringComparison.OrdinalIgnoreCase))
        {
            return $"{CleaningGroups.Count.ToString(CultureInfo.InvariantCulture)} cleanup decision(s) ready across {totalMessageCount.ToString(CultureInfo.InvariantCulture)} message(s).";
        }

        return $"{SelectedCleaningGroupFilter.Label}: {visible.Count.ToString(CultureInfo.InvariantCulture)} of {CleaningGroups.Count.ToString(CultureInfo.InvariantCulture)} cleanup decision(s), affecting {messageCount.ToString(CultureInfo.InvariantCulture)} message(s).";
    }

    private string BuildSelectedCleaningDecisionSummary()
    {
        if (SelectedCleaningGroup is null)
        {
            return "Choose a cleanup decision to see scope, risk, and the recommended action.";
        }

        var learned = SelectedCleaningGroup.HasLearnedDecision
            ? $" {SelectedCleaningGroup.LearnedDecisionDetail}"
            : string.Empty;
        return $"This decision affects {SelectedCleaningGroup.CountLabel} across {SelectedCleaningGroup.ScopeLabel}; {SelectedCleaningGroup.EligibilityLabel}. " +
               $"Tapal recommends: {SelectedCleaningGroup.RecommendedAction}.{learned}";
    }

    private string BuildSelectedCleaningActionImpactSummary()
    {
        if (SelectedCleaningGroup is null)
        {
            return "Choose a cleanup decision before applying mail changes.";
        }

        if (SelectedCleaningAction is null)
        {
            return "Choose what should happen to this group. Tapal will preview scope before changing mail.";
        }

        var group = SelectedCleaningGroup;
        return SelectedCleaningAction.ActionKey switch
        {
            "mark-read" => $"Impact: mark {group.EligibleCount.ToString(CultureInfo.InvariantCulture)} eligible message(s) as read. Mail stays in the same folders.",
            "archive" => $"Impact: move eligible mail in this decision to Archive. {group.UnreadLabel}.",
            "move" => SelectedMoveTarget is null
                ? "Impact: choose a destination folder before Tapal can move this decision."
                : $"Impact: review every eligible row and each account's matching destination for {SelectedMoveTarget.DisplayName}. Accounts without a safe match are skipped and shown in the result.",
            "label" => SelectedLabelTarget is null
                ? "Impact: choose a label or category before Tapal can update this decision."
                : $"Impact: apply {SelectedLabelTarget.DisplayName} where that account supports the label or category.",
            "safe-sender" => $"Impact: remember senders in {group.Title} as safe for future scans. Current mail stays in place.",
            "block-sender" => $"Impact: remember senders in {group.Title} as blocked for future scans. Current mail stays in place.",
            "block-junk" => $"Impact: block the senders and move eligible current mail to Junk after confirmation.",
            "junk" => $"Impact: move eligible mail in this decision to Junk after confirmation.",
            "trash" => $"Impact: move eligible mail in this decision to Trash after confirmation.",
            "unsubscribe" => group.HasOneClickUnsubscribeOption
                ? "Impact: ask for confirmation, then send a standards-based one-click unsubscribe request."
                : group.HasMailtoUnsubscribeOption
                    ? "Impact: prepare a visible unsubscribe email draft for review. Tapal does not send it automatically."
                    : "Impact: no standards-based unsubscribe action is available yet; keep, archive, junk, or create a rule instead.",
            "unsubscribe-archive" => BuildCombinedUnsubscribeImpactSummary("archive"),
            "unsubscribe-mark-read" => BuildCombinedUnsubscribeImpactSummary("mark read"),
            _ => $"Impact: {SelectedCleaningAction.Detail}"
        };
    }

    private string BuildCombinedUnsubscribeImpactSummary(string followUpAction)
    {
        if (SelectedCleaningGroup is null)
        {
            return "Impact: choose a cleanup decision before applying combined unsubscribe cleanup.";
        }

        return SelectedCleaningGroup.HasOneClickUnsubscribeOption
            ? $"Impact: ask for confirmation, send a standards-based one-click unsubscribe request, then {followUpAction} eligible local messages if the request succeeds."
            : SelectedCleaningGroup.HasMailtoUnsubscribeOption
                ? "Impact: prepare a visible unsubscribe draft for review. Follow-up cleanup is not applied automatically until you send the draft or choose it separately."
                : "Impact: no standards-based unsubscribe action is available yet; keep, archive, junk, or create a rule instead.";
    }

    private string BuildSelectedCleaningProviderCapabilitySummary()
    {
        if (SelectedCleaningGroup is null || SelectedCleaningAction is null)
        {
            return "Capability check: choose a cleanup decision and action.";
        }

        var accountIds = SelectedCleaningGroup.AccountIds.Count == 0
            ? []
            : SelectedCleaningGroup.AccountIds.Distinct(StringComparer.Ordinal).ToArray();
        if (accountIds.Length == 0)
        {
            return "Capability check: Tapal will resolve account support when the group is applied.";
        }

        return SelectedCleaningAction.ActionKey switch
        {
            "move" => BuildCleaningMoveCapabilitySummary(accountIds),
            "label" => BuildCleaningLabelCapabilitySummary(accountIds),
            "safe-sender" or "block-sender" =>
                $"Capability check: sender trust is local Tapal policy for {FormatAccountScope(accountIds)}; current mail is not moved.",
            "unsubscribe" =>
                "Capability check: unsubscribe uses standards-based message headers and explicit user approval, not provider-specific bulk mutation.",
            "unsubscribe-archive" =>
                $"Capability check: unsubscribe uses standards-based message headers and explicit user approval. Post-success archive cleanup: {BuildProviderReplayCapabilitySummary(accountIds, "Archive").Replace("Capability check: ", string.Empty, StringComparison.Ordinal)}",
            "unsubscribe-mark-read" =>
                $"Capability check: unsubscribe uses standards-based message headers and explicit user approval. Post-success mark-read cleanup: {BuildProviderReplayCapabilitySummary(accountIds, "Mark Read").Replace("Capability check: ", string.Empty, StringComparison.Ordinal)}",
            "mark-read" or "archive" or "junk" or "trash" or "block-junk" =>
                BuildProviderReplayCapabilitySummary(accountIds, SelectedCleaningAction.Label),
            _ =>
                $"Capability check: Tapal will apply {SelectedCleaningAction.Label} only where the selected account scope supports it."
        };
    }

    private IReadOnlyList<CleaningApprovalChecklistItemViewModel> BuildSelectedCleaningApprovalChecklist()
    {
        if (SelectedCleaningGroup is null)
        {
            return
            [
                new(
                    "01",
                    "Choose a group",
                    "Waiting",
                    "Select a cleanup decision before Tapal can show scope, risk, provider coverage, and recovery.",
                    true)
            ];
        }

        var group = SelectedCleaningGroup;
        var isHighRisk = string.Equals(group.Risk, nameof(CleaningRiskLevel.High), StringComparison.OrdinalIgnoreCase);
        var actionState = SelectedCleaningAction is null ? "Needed" : SelectedCleaningAction.Label;
        var actionDetail = SelectedCleaningAction is null
            ? "Choose what should happen to this group. Tapal will keep Apply disabled when required targets are missing."
            : SelectedCleaningActionImpactSummary;

        return
        [
            new(
                "01",
                "Scope",
                BuildCleaningScopeChecklistState(group),
                $"{group.CountLabel} total; {group.ScopeLabel}; {group.UnreadLabel}; messages range {group.DateRangeLabel}. Protected messages are skipped.",
                group.HasProtectedMessages),
            new(
                "02",
                "Risk and signals",
                isHighRisk ? "Review" : "Ready",
                isHighRisk
                    ? "High-risk mail is protected by default. Review the samples below before narrowing or changing this group."
                    : $"{group.ConfidenceLabel}. Signals: {group.SignalSummary}.",
                isHighRisk),
            new(
                "03",
                "Action",
                actionState,
                actionDetail,
                SelectedCleaningAction is null),
            new(
                "04",
                "Provider coverage",
                "Checked",
                SelectedCleaningProviderCapabilitySummary,
                false),
            new(
                "05",
                "Recovery and audit",
                BuildCleaningRecoveryState(),
                BuildCleaningRecoveryDetail(),
                false)
        ];
    }

    private static string BuildCleaningScopeChecklistState(CleaningGroupViewModel group)
    {
        var eligible = group.EligibleCount == 1 ? "1 eligible" : $"{group.EligibleCount} eligible";
        if (!group.HasProtectedMessages)
        {
            return eligible;
        }

        var protectedLabel = group.ProtectedCount == 1 ? "1 protected" : $"{group.ProtectedCount} protected";
        return $"{eligible}; {protectedLabel}";
    }

    private string BuildCleaningRecoveryState()
    {
        if (SelectedCleaningAction is null)
        {
            return "Waiting";
        }

        return SelectedCleaningAction.IsDestructive ||
            string.Equals(SelectedCleaningAction.ActionKey, "move", StringComparison.Ordinal) ||
            IsCleaningUnsubscribeAction(SelectedCleaningAction.ActionKey)
            ? "Confirm"
            : "Audited";
    }

    private string BuildCleaningRecoveryDetail()
    {
        if (SelectedCleaningAction is null)
        {
            return "Choose an action to see whether confirmation, provider replay, cancellation, or local preference reversal applies.";
        }

        return SelectedCleaningAction.ActionKey switch
        {
            "unsubscribe" or "unsubscribe-archive" or "unsubscribe-mark-read" =>
                "Unsubscribe requests are irreversible once sent. Tapal asks for explicit approval, records a redacted event, and only runs follow-up cleanup after a successful one-click request.",
            "safe-sender" or "block-sender" =>
                "Sender trust changes are local Tapal preferences. They are audited and can be reversed from Safety or Cleanup preferences.",
            "block-junk" =>
                "Tapal asks for confirmation, saves blocked senders locally, queues eligible Junk moves, and records a cancellable cleanup batch before provider replay.",
            "move" =>
                "Tapal confirms every account and exact selected row before moving. Unavailable or ambiguous account destinations are shown as skips; uncertain results stay available for review.",
            "label" =>
                "Tapal applies matching labels/categories per account; local-only labels stay local until a provider path is mapped.",
            "mark-read" or "archive" or "junk" or "trash" =>
                "Tapal records a cleanup batch, queues provider replay where supported, and keeps ready/paused/review/cancelled progress visible in Clean and Settings.",
            _ =>
                "Tapal records the approved cleanup decision in the local audit trail before changing mail."
        };
    }

    private string BuildCleaningMoveCapabilitySummary(IReadOnlyList<string> accountIds)
    {
        if (SelectedMoveTarget is null)
            return "Capability check: choose a destination folder before Tapal can verify an exact Move.";
        var targets = MoveTargets.ToArray();
        var matching = 0;
        var missing = 0;
        var ambiguous = 0;
        foreach (var accountId in accountIds.Distinct(StringComparer.Ordinal))
        {
            var (_, skip) = FindExactCleaningMoveTarget(accountId, SelectedMoveTarget, targets);
            if (skip == CleaningMovePlannedSkipReason.None) matching++;
            else if (skip == CleaningMovePlannedSkipReason.AmbiguousDestination) ambiguous++;
            else missing++;
        }
        return $"Capability preview: {matching.ToString(CultureInfo.InvariantCulture)} account(s) have one matching destination; {missing.ToString(CultureInfo.InvariantCulture)} have none; {ambiguous.ToString(CultureInfo.InvariantCulture)} are ambiguous. Tapal confirms rows, account writers, and folder routes at approval before any move.";
    }

    private string BuildCleaningLabelCapabilitySummary(IReadOnlyList<string> accountIds)
    {
        if (SelectedLabelTarget is null)
        {
            return "Capability check: choose a label or category before Tapal can verify provider support.";
        }

        var matchingTargets = accountIds
            .Select(accountId => (AccountId: accountId, Target: ResolveCleaningLabelTargetForAccount(accountId, SelectedLabelTarget)))
            .Where(item => item.Target is not null)
            .ToArray();
        var matching = matchingTargets.Length;
        var skipped = Math.Max(0, accountIds.Count - matching);
        var targetAccount = AccountName(SelectedLabelTarget.AccountId);
        var capability = ResolveAccountCapability(SelectedLabelTarget.AccountId);
        var providerPart = capability.SupportsLabels && !string.IsNullOrWhiteSpace(SelectedLabelTarget.ProviderPath)
            ? "provider replay is available for this label/category"
            : "this label/category is local-only for the selected provider";
        var providerReplay = matchingTargets.Count(item =>
            item.Target is { ProviderPath.Length: > 0 } &&
            ResolveAccountCapability(item.AccountId).SupportsLabels);
        var localOnly = Math.Max(0, matching - providerReplay);
        var replayPart = localOnly == 0
            ? $"provider replay is available for {providerReplay.ToString(CultureInfo.InvariantCulture)} account(s)"
            : $"provider replay is available for {providerReplay.ToString(CultureInfo.InvariantCulture)} account(s); {localOnly.ToString(CultureInfo.InvariantCulture)} account(s) stay local-only";
        return skipped == 0
            ? $"Capability check: Label target starts in {targetAccount}; matching labels/categories exist for {FormatAccountScope(accountIds)}; {replayPart}."
            : $"Capability check: Label target starts in {targetAccount}; {matching.ToString(CultureInfo.InvariantCulture)} account(s) have a matching label/category and {skipped.ToString(CultureInfo.InvariantCulture)} account(s) will be skipped. {providerPart}.";
    }

    private string BuildProviderReplayCapabilitySummary(
        IReadOnlyList<string> accountIds,
        string actionLabel)
    {
        var providerBacked = accountIds.Count(accountId => ResolveAccountCapability(accountId).SupportsProviderReplay);
        var localOnly = Math.Max(0, accountIds.Count - providerBacked);
        return localOnly == 0
            ? $"Capability check: {actionLabel} has provider replay coverage for {FormatAccountScope(accountIds)}."
            : $"Capability check: {actionLabel} has provider replay for {providerBacked.ToString(CultureInfo.InvariantCulture)} account(s); {localOnly.ToString(CultureInfo.InvariantCulture)} imported/local account(s) stay local-only.";
    }

    private LabelCategoryTargetViewModel? ResolveCleaningLabelTargetForAccount(
        string accountId,
        LabelCategoryTargetViewModel selectedTarget) =>
        LabelTargets.FirstOrDefault(target =>
            string.Equals(target.AccountId, accountId, StringComparison.Ordinal) &&
            IsMatchingCleaningLabelTarget(
                target.Id,
                target.Name,
                target.ProviderPath,
                target.AccountId,
                selectedTarget));

    private static bool IsMatchingCleaningLabelTarget(
        string id,
        string name,
        string? providerPath,
        string accountId,
        LabelCategoryTargetViewModel selectedTarget)
    {
        if (string.Equals(accountId, selectedTarget.AccountId, StringComparison.Ordinal) &&
            string.Equals(id, selectedTarget.Id, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(providerPath) &&
            !string.IsNullOrWhiteSpace(selectedTarget.ProviderPath) &&
            string.Equals(providerPath, selectedTarget.ProviderPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(name, selectedTarget.Name, StringComparison.CurrentCultureIgnoreCase);
    }

    private async Task<MailLabel?> ResolveCleaningLabelAsync(
        string accountId,
        LabelCategoryTargetViewModel selectedTarget,
        CancellationToken cancellationToken)
    {
        var labels = await queryService.ListLabelsAsync(accountId, cancellationToken);
        return labels.FirstOrDefault(label =>
            IsMatchingCleaningLabelTarget(
                label.Id,
                label.Name,
                label.ProviderPath,
                label.AccountId,
                selectedTarget));
    }

    private CleaningAccountCapability ResolveAccountCapability(string accountId)
    {
        var account = Accounts.FirstOrDefault(item => string.Equals(item.Id, accountId, StringComparison.Ordinal));
        if (account is null)
        {
            return CleaningAccountCapability.LocalOnly;
        }

        var exact = ProviderCapabilityMatrix.All.FirstOrDefault(profile =>
            string.Equals(profile.Id, account.Provider, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return new CleaningAccountCapability(exact.Kind, exact.Capabilities);
        }

        if (Enum.TryParse<MailProviderKind>(account.Provider, ignoreCase: true, out var providerKind))
        {
            var byKind = ProviderCapabilityMatrix.All.FirstOrDefault(profile => profile.Kind == providerKind);
            if (byKind is not null)
            {
                return new CleaningAccountCapability(byKind.Kind, byKind.Capabilities);
            }
        }

        return CleaningAccountCapability.LocalOnly;
    }

    private string AccountName(string accountId) =>
        Accounts.FirstOrDefault(item => string.Equals(item.Id, accountId, StringComparison.Ordinal))?.Name ??
        accountId;

    private string FormatAccountScope(IReadOnlyCollection<string> accountIds) =>
        accountIds.Count == 1
            ? AccountName(accountIds.First())
            : $"{accountIds.Count.ToString(CultureInfo.InvariantCulture)} account(s)";

    private sealed record CleaningAccountCapability(
        MailProviderKind Kind,
        ProviderCapabilities Capabilities)
    {
        public static CleaningAccountCapability LocalOnly { get; } =
            new(MailProviderKind.Maildir, new ProviderCapabilities(false, false, false, false, false, false, true, false, false, false));

        public bool SupportsLabels => Capabilities.SupportsLabels;

        public bool SupportsProviderReplay =>
            Kind is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph or MailProviderKind.ImapSmtp;
    }

    private string BuildCleaningAssistantPreview()
    {
        if (SelectedCleaningGroup is null)
        {
            return "Select a cleanup group to review count, signals, and recommended action.";
        }

        if (SelectedCleaningAction is null)
        {
            var learned = SelectedCleaningGroup.HasLearnedDecision
                ? $"{SelectedCleaningGroup.LearnedDecisionLabel}. "
                : string.Empty;
            return $"{learned}{SelectedCleaningGroup.PreviewSummary} Choose a local action to preview execution.";
        }

        if (string.Equals(SelectedCleaningGroup.Risk, nameof(CleaningRiskLevel.High), StringComparison.OrdinalIgnoreCase))
        {
            return $"{SelectedCleaningGroup.Title} is protected high-risk mail. Review samples before any bulk action.";
        }

        if (IsCleaningUnsubscribeAction(SelectedCleaningAction.ActionKey))
        {
            return SelectedCleaningGroup.HasOneClickUnsubscribeOption
                ? $"{SelectedCleaningGroup.UnsubscribeActionSummary} Apply will ask for confirmation before sending an RFC 8058 one-click POST{BuildPostUnsubscribePreviewClause(SelectedCleaningAction.ActionKey)}."
                : SelectedCleaningGroup.HasMailtoUnsubscribeOption
                    ? $"{SelectedCleaningGroup.UnsubscribeActionSummary} Apply will prepare a visible unsubscribe email draft; follow-up cleanup is not automatic."
                    : $"{SelectedCleaningGroup.UnsubscribeActionSummary} Future one-click/web unsubscribe execution will require explicit approval and will not scrape arbitrary web pages.";
        }

        if (string.Equals(SelectedCleaningAction.ActionKey, "move", StringComparison.OrdinalIgnoreCase))
        {
            return SelectedMoveTarget is null
                ? $"{SelectedCleaningGroup.PreviewSummary} Choose a destination folder to preview the group move."
                : $"Move: {SelectedCleaningGroup.EligibilityLabel}; use {SelectedMoveTarget.DisplayName} as the destination pattern for matching folders in each account. Review every account and safe skip before any move.";
        }

        if (string.Equals(SelectedCleaningAction.ActionKey, "label", StringComparison.OrdinalIgnoreCase))
        {
            return SelectedLabelTarget is null
                ? $"{SelectedCleaningGroup.PreviewSummary} Choose a label/category to preview the group update."
                : $"Apply {SelectedLabelTarget.DisplayName}: {SelectedCleaningGroup.CountLabel}. Tapal will use matching labels/categories in each account when available and skip only accounts without a safe match.";
        }

        if (string.Equals(SelectedCleaningAction.ActionKey, "safe-sender", StringComparison.OrdinalIgnoreCase))
        {
            return $"Mark sender safe: Tapal will save normalized senders from '{SelectedCleaningGroup.Title}' as safe senders. Safe senders override blocked sender entries and future cleanup suggestions. Current mail stays in place.";
        }

        if (string.Equals(SelectedCleaningAction.ActionKey, "block-sender", StringComparison.OrdinalIgnoreCase))
        {
            return $"Block sender: Tapal will save normalized senders from '{SelectedCleaningGroup.Title}' as blocked senders for future cleanup. Current mail stays in place.";
        }

        if (string.Equals(SelectedCleaningAction.ActionKey, "block-junk", StringComparison.OrdinalIgnoreCase))
        {
            return $"Block + Junk: Tapal will save normalized senders from '{SelectedCleaningGroup.Title}' as blocked senders and move eligible current messages to Junk. Destructive actions require confirmation before running.";
        }

        var confirmation = SelectedCleaningAction.IsDestructive
            ? " Destructive actions require confirmation before running."
            : string.Empty;
        return $"{SelectedCleaningAction.Label}: {SelectedCleaningGroup.CountLabel}; {SelectedCleaningGroup.ScopeLabel}; {SelectedCleaningGroup.UnsubscribeStatus}.{confirmation}";
    }

    private async Task ExecuteCleaningGroupActionAsync(
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        IReadOnlyList<MessageRowViewModel> rows,
        CleaningGroupActionApproval? approval = null)
    {
        RequireAppEffect(TapalAppEffect.ImportOrCleanup);
        var senderAction = action.ActionKey is "safe-sender" or "block-sender" or "block-junk";
        var senderSelectionAtStart = Volatile.Read(ref cleaningGroupActionSelectionRevision);
        bool OwnsSenderAction() => !disposed &&
            ReferenceEquals(group, SelectedCleaningGroup) &&
            ReferenceEquals(action, SelectedCleaningAction) &&
            senderSelectionAtStart == Volatile.Read(ref cleaningGroupActionSelectionRevision);
        if (statusPresentationActor?.IsHeadless == true &&
            senderAction)
        {
            StatusText = "Cleaning sender actions require the live Tapal view";
            return;
        }
        if (group.IsHighRisk || rows.Count == 0 || !CanMutateMessages(rows,
                independentlyOwnedCleaningScope: true,
                allowReadOnlyCleaningMoveSkips: string.Equals(action.ActionKey, "move", StringComparison.Ordinal)))
        {
            CleaningAssistantPreview = rows.Count == 0
                ? "No current local messages match this cleanup group anymore."
                : "The cleanup group is protected or read-only. Review it again before applying an action.";
            StatusText = "Cleaning action unavailable";
            return;
        }

        rows = rows.DistinctBy(row => (row.AccountId, row.Id)).ToArray();
        string? appliedMessage = null;
        string? imapHoldStatus = null;
        var completed = 0;
        var batchItems = new List<CleaningOperationBatchItem>();
        CleaningOperationBatchActiveIntent? admittedIntent = null;
        IReadOnlyList<MessageRowViewModel> batchSourceRows = rows;
        var holdAfterSenderFinalization = false;
        var abortAfterSenderFinalization = false;
        switch (action.ActionKey)
        {
            case "mark-read":
                admittedIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    BuildCleaningRowIntentItems(rows, nameof(MessageOperationKind.MarkRead)),
                    CancellationToken.None);
                if (admittedIntent is null) return;
                var markReadItems = await MarkRowsReadAsync(rows, "Cleaning Assistant mark read", independentlyOwnedCleaningScope: true);
                batchItems.AddRange(markReadItems);
                completed = markReadItems.Count(IsCompletedCleaningOperationItem);
                break;
            case "archive":
                admittedIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    BuildCleaningRowIntentItems(rows, nameof(MessageOperationKind.Archive)),
                    CancellationToken.None);
                if (admittedIntent is null) return;
                var archived = await MoveRowsToWellKnownFolderAsync(rows, WellKnownFolder.Archive, "Cleaning Assistant archive", independentlyOwnedCleaningScope: true);
                batchItems.AddRange(archived.Items);
                completed = archived.Completed;
                imapHoldStatus = archived.ImapHoldStatus;
                break;
            case "move":
                if (approval?.Move is not { } exactMove ||
                    !approval.Matches(group, action, rows) ||
                    !OwnsCleaningExactMoveApproval(exactMove, rows))
                {
                    StatusText = "The approved Cleaning Move changed. Review it again; no move started.";
                    CleaningAssistantPreview = StatusText;
                    return;
                }
                await ExecuteCleaningExactMoveAsync(group, action, rows, approval, exactMove);
                return;
            case "label":
                if (SelectedLabelTarget is null)
                {
                    StatusText = "Choose a label or category before updating cleanup mail";
                    return;
                }

                admittedIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    BuildCleaningRowIntentItems(
                        rows,
                        nameof(MessageOperationKind.ApplyLabel),
                        targetLabelId: SelectedLabelTarget.Id,
                        targetDisplayName: SelectedLabelTarget.DisplayName),
                    CancellationToken.None);
                if (admittedIntent is null) return;
                var labeled = await ApplyCleaningRowsLabelAsync(rows, SelectedLabelTarget);
                batchItems.AddRange(labeled.Items);
                completed = labeled.Completed;
                appliedMessage = $"Applied {labeled.Completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s) to {SelectedLabelTarget.DisplayName}.";
                break;
            case "safe-sender":
            case "block-sender":
                var senderKind = action.ActionKey == "safe-sender"
                    ? SenderPreferenceKind.Safe
                    : SenderPreferenceKind.Blocked;
                var senderOp = senderKind == SenderPreferenceKind.Safe ? "SafeSender" : "BlockSender";
                var senderInputs = PrepareSenderBatchInputs(rows);
                if (senderInputs.Length == 0)
                {
                    CleaningAssistantPreview = "No eligible sender addresses match this cleanup group anymore.";
                    StatusText = "Cleaning action unavailable";
                    return;
                }
                var senderRowMap = rows.ToDictionary(row => (row.AccountId, row.Id));
                batchSourceRows = senderInputs.Select(s => senderRowMap[(s.AccountId, s.Id)]).ToArray();
                admittedIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    senderInputs.Select(s => new CleaningOperationBatchIntentItem(
                        s.AccountId, s.Id, senderOp, null, null, null, null)).ToArray(),
                    CancellationToken.None);
                if (admittedIntent is null) return;
                var senderOutcome = await SaveCleaningGroupSenderPreferencesAsync(rows, senderKind);
                batchItems.AddRange(senderOutcome.Items);
                completed = senderOutcome.Completed;
                abortAfterSenderFinalization = !OwnsSenderAction() ||
                    senderOutcome.MutationRevision != Volatile.Read(ref senderSettingsMutationRevision);
                appliedMessage = senderKind == SenderPreferenceKind.Safe
                    ? $"Marked {senderOutcome.Completed.ToString(CultureInfo.InvariantCulture)} sender(s) safe from {group.Title}."
                    : $"Blocked {senderOutcome.Completed.ToString(CultureInfo.InvariantCulture)} sender(s) from {group.Title}.";
                break;
            case "block-junk":
                var blockSenders = PrepareSenderBatchInputs(rows);
                if (blockSenders.Length == 0)
                {
                    CleaningAssistantPreview = "No eligible sender addresses match this cleanup group anymore.";
                    StatusText = "Cleaning action unavailable";
                    return;
                }
                var blockRowMap = rows.ToDictionary(row => (row.AccountId, row.Id));
                var blockSenderRows = blockSenders.Select(s => blockRowMap[(s.AccountId, s.Id)]).ToArray();
                var senderBlockIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    blockSenders.Select(s => new CleaningOperationBatchIntentItem(
                        s.AccountId, s.Id, "BlockSender", null, null, null, null)).ToArray(),
                    CancellationToken.None);
                if (senderBlockIntent is null) return;
                var blockedAndMoved = await SaveCleaningGroupSenderPreferencesAsync(rows, SenderPreferenceKind.Blocked);
                await RecordCleaningOperationBatchAsync(
                    group,
                    action,
                    blockSenderRows,
                    senderBlockIntent,
                    blockedAndMoved.Items,
                    CancellationToken.None);
                if (!OwnsSenderAction() ||
                    blockedAndMoved.MutationRevision != Volatile.Read(ref senderSettingsMutationRevision))
                    return;
                if (!blockedAndMoved.CanContinueMailMove)
                {
                    // The two-part action cannot move mail after its sender
                    // block half was refused, partly saved, or has an
                    // unconfirmed encrypted-file outcome.
                    CleaningAssistantPreview =
                        blockedAndMoved.Completed > 0
                            ? "Some sender blocks were saved, but this group needs review. No mail was moved to Junk."
                            : "No complete sender block was confirmed, so no mail was moved to Junk. Review the group and retry.";
                    if (!OwnsSenderAction()) return;
                    var headlineBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
                    if (OwnsSenderAction() &&
                        Interlocked.Read(ref forwardStatusAssignmentVersion) == headlineBefore)
                        SetStatusText("Block and Junk held before mail move",
                            assignment => assignment == headlineBefore + 1 &&
                                OwnsSenderAction());
                    return;
                }
                admittedIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    BuildCleaningRowIntentItems(rows, nameof(MessageOperationKind.Move)),
                    CancellationToken.None);
                if (admittedIntent is null)
                {
                    holdAfterSenderFinalization = true;
                    break;
                }
                var movedToJunk = await MoveRowsToWellKnownFolderAsync(rows, WellKnownFolder.Junk, "Cleaning Assistant block and junk", independentlyOwnedCleaningScope: true);
                batchItems.AddRange(movedToJunk.Items);
                completed = blockedAndMoved.Completed + movedToJunk.Completed;
                imapHoldStatus = movedToJunk.ImapHoldStatus;
                appliedMessage = $"Blocked {blockedAndMoved.Completed.ToString(CultureInfo.InvariantCulture)} sender(s) and moved {movedToJunk.Completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s) to Junk.";
                break;
            case "junk":
                admittedIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    BuildCleaningRowIntentItems(rows, nameof(MessageOperationKind.Move)),
                    CancellationToken.None);
                if (admittedIntent is null) return;
                var junked = await MoveRowsToWellKnownFolderAsync(rows, WellKnownFolder.Junk, "Cleaning Assistant junk", independentlyOwnedCleaningScope: true);
                batchItems.AddRange(junked.Items);
                completed = junked.Completed;
                imapHoldStatus = junked.ImapHoldStatus;
                break;
            case "trash":
                admittedIntent = await TryAdmitCleaningActionIntentAsync(
                    group,
                    action,
                    BuildCleaningRowIntentItems(rows, nameof(MessageOperationKind.Delete)),
                    CancellationToken.None);
                if (admittedIntent is null) return;
                var trashed = await MoveRowsToWellKnownFolderAsync(rows, WellKnownFolder.Trash, "Cleaning Assistant trash", independentlyOwnedCleaningScope: true);
                batchItems.AddRange(trashed.Items);
                completed = trashed.Completed;
                imapHoldStatus = trashed.ImapHoldStatus;
                break;
            default:
                CleaningAssistantPreview = $"{action.Label} is not available for this cleanup group. Choose another action or refresh the scan.";
                StatusText = "Cleaning action unavailable";
                return;
        }

        if (holdAfterSenderFinalization || admittedIntent is null)
        {
            return;
        }

        await RecordCleaningOperationBatchAsync(
            group,
            action,
            batchSourceRows,
            admittedIntent,
            batchItems,
            CancellationToken.None);
        if (abortAfterSenderFinalization || (senderAction && !OwnsSenderAction())) return;
        appliedMessage ??= $"{action.Label} applied to {completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s).";
        AddAudit("User", "Cleaning Assistant applied", $"{action.Label}: {completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s)");
        var folderRefreshConfirmed = false;
        try
        {
            folderRefreshConfirmed = await LoadFoldersAndMessagesAsync(CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            folderRefreshConfirmed = false;
        }
        if (!folderRefreshConfirmed)
        {
            appliedMessage = $"{appliedMessage} Refresh mail to confirm the updated view.";
        }
        if (senderAction && !OwnsSenderAction()) return;
        var postRefreshOwned = !senderAction;
        CleaningGroupViewModel? postRefreshGroup = null;
        long postRefreshSelectionRevision = 0;
        await LoadCleaningAssistantAsync(
            CancellationToken.None,
            onBeforeProjectGroups: senderAction
                ? () => postRefreshOwned = OwnsSenderAction()
                : null,
            onAfterProjectGroups: senderAction
                ? () =>
                {
                    if (!postRefreshOwned) return;
                    postRefreshGroup = SelectedCleaningGroup;
                    postRefreshSelectionRevision = Volatile.Read(ref cleaningGroupActionSelectionRevision);
                }
                : null);
        bool OwnsPostRefreshSenderAction() => !disposed &&
            postRefreshOwned &&
            ReferenceEquals(postRefreshGroup, SelectedCleaningGroup) &&
            ReferenceEquals(action, SelectedCleaningAction) &&
            postRefreshSelectionRevision == Volatile.Read(ref cleaningGroupActionSelectionRevision);
        if (senderAction && !OwnsPostRefreshSenderAction()) return;
        CleaningLoading.SetReady(CleaningAssistantSummary);
        if (senderAction && !OwnsPostRefreshSenderAction()) return;
        CleaningAssistantPreview = imapHoldStatus is null
            ? appliedMessage
            : $"{appliedMessage} {imapHoldStatus}";
        if (imapHoldStatus is not null)
            BulkActionStatus = StatusText = imapHoldStatus;
    }

    private async Task<string?> ExecutePostUnsubscribeCleanupAsync(
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        CleaningUnsubscribeApproval approval,
        CancellationToken cancellationToken)
    {
        var isArchive = IsCleaningUnsubscribeArchiveAction(action.ActionKey);
        var isMarkRead = IsCleaningUnsubscribeMarkReadAction(action.ActionKey);
        if (!isArchive && !isMarkRead)
        {
            return null;
        }

        if (!await IsCleaningUnsubscribeApprovalCurrentAsync(
                approval,
                group,
                action,
                group.OneClickUnsubscribeOption))
        {
            return "Follow-up cleanup held because the approved group or action changed after the unsubscribe request.";
        }

        var rows = await ResolveCleaningGroupRowsAsync(group, cancellationToken);
        if (!await IsCleaningUnsubscribeApprovalCurrentAsync(
                approval,
                group,
                action,
                group.OneClickUnsubscribeOption) ||
            !await approval.MatchesRowsAsync(rows) ||
            !CanMutateMessages(rows, independentlyOwnedCleaningScope: true))
        {
            return "Follow-up cleanup held because current eligible messages, accounts, or protection scope no longer match the approved group.";
        }

        rows = rows.DistinctBy(row => (row.AccountId, row.Id)).ToArray();
        var unsubscribeOperationKind = isArchive
            ? nameof(MessageOperationKind.Archive)
            : nameof(MessageOperationKind.MarkRead);
        var admittedIntent = await TryAdmitCleaningActionIntentAsync(
            group,
            action,
            BuildCleaningRowIntentItems(rows, unsubscribeOperationKind),
            cancellationToken);
        if (admittedIntent is null)
        {
            return "Follow-up cleanup held because another active batch overlaps this scope or secure storage is unavailable.";
        }

        IReadOnlyList<CleaningOperationBatchItem> batchItems;
        int completed;
        string detail;
        if (isArchive)
        {
            var archived = await MoveRowsToWellKnownFolderAsync(rows, WellKnownFolder.Archive, "Cleaning Assistant unsubscribe and archive", independentlyOwnedCleaningScope: true);
            batchItems = archived.Items;
            completed = archived.Completed;
            detail = archived.ImapHoldStatus is null
                ? $"Archived {completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s)."
                : $"Follow-up cleanup held: archived {completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s); {archived.ImapHoldStatus}";
        }
        else
        {
            batchItems = await MarkRowsReadAsync(rows, "Cleaning Assistant unsubscribe and mark read", independentlyOwnedCleaningScope: true);
            completed = batchItems.Count(IsCompletedCleaningOperationItem);
            detail = $"Marked {completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s) read.";
        }

        await RecordCleaningOperationBatchAsync(
            group,
            action,
            rows,
            admittedIntent,
            batchItems,
            cancellationToken);
        AddAudit("User", "Cleaning Assistant applied", $"{action.Label}: {completed.ToString(CultureInfo.InvariantCulture)} cleanup message(s)");
        var folderRefreshConfirmed = false;
        try
        {
            folderRefreshConfirmed = await LoadFoldersAndMessagesAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            folderRefreshConfirmed = false;
        }
        if (!folderRefreshConfirmed)
        {
            detail = $"{detail} Refresh mail to confirm the updated view.";
        }
        await LoadCleaningAssistantAsync(cancellationToken);
        return detail;
    }

    private static CleaningOperationBatchActiveIntent BuildCleaningActionIntent(
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        IReadOnlyList<CleaningOperationBatchIntentItem> intentItems) =>
        new(
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            group.Id,
            group.Title,
            action.ActionKey,
            action.Label,
            intentItems,
            []);

    private static CleaningOperationBatchIntentItem[] BuildCleaningRowIntentItems(
        IReadOnlyList<MessageRowViewModel> rows,
        string operationKind,
        string? targetFolderId = null,
        string? targetLabelId = null,
        string? targetDisplayName = null) =>
        rows.Select(row => new CleaningOperationBatchIntentItem(
            row.AccountId,
            row.Id,
            operationKind,
            targetFolderId,
            targetLabelId,
            null,
            targetDisplayName)).ToArray();

    private async Task<CleaningOperationBatchActiveIntent?> TryAdmitCleaningActionIntentAsync(
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        IReadOnlyList<CleaningOperationBatchIntentItem> intentItems,
        CancellationToken cancellationToken)
    {
        if (intentItems.Count == 0)
        {
            return null;
        }

        var proposed = BuildCleaningActionIntent(group, action, intentItems);
        try
        {
            return await cleaningOperationBatchStore.AdmitNewAsync(proposed, cancellationToken);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CleaningOperationBatchSummary =
                "The cleanup action is held because another active batch overlaps this scope or secure storage is unavailable.";
            CleaningAssistantPreview = CleaningOperationBatchSummary;
            StatusText = "Cleaning action held";
            AddAudit("TAPAL", "Cleaning action held", exception.GetType().Name);
            return null;
        }
    }

    private async Task RecordCleaningOperationBatchAsync(
        CleaningGroupViewModel group,
        CleaningActionOptionViewModel action,
        IReadOnlyList<MessageRowViewModel> sourceRows,
        CleaningOperationBatchActiveIntent admittedIntent,
        IReadOnlyList<CleaningOperationBatchItem> items,
        CancellationToken cancellationToken)
    {
        var effectiveItems = items.Count > 0
            ? items
            : admittedIntent.Items.Select(intentItem => new CleaningOperationBatchItem(
                intentItem.MessageId,
                intentItem.AccountId,
                intentItem.OperationKind,
                CleaningOperationItemState.Skipped,
                "No eligible message changed.",
                null)).ToArray();
        var requestedCount = effectiveItems.Count;
        var groupAccountIds = group.AccountIds.ToArray();
        var rowAccountIds = sourceRows.Select(row => row.AccountId)
            .Distinct(StringComparer.Ordinal).ToArray();
        var intentAccountIds = admittedIntent.Items.Select(item => item.AccountId)
            .ToHashSet(StringComparer.Ordinal);
        var sourceAccountScopeComplete = requestedCount > 0 &&
            group.AccountCount > 0 && groupAccountIds.Length == group.AccountCount &&
            groupAccountIds.All(id => !string.IsNullOrWhiteSpace(id)) &&
            groupAccountIds.Distinct(StringComparer.Ordinal).Count() == groupAccountIds.Length &&
            sourceRows.All(row => !string.IsNullOrWhiteSpace(row.AccountId)) &&
            rowAccountIds.All(id => groupAccountIds.Contains(id, StringComparer.Ordinal)) &&
            groupAccountIds.ToHashSet(StringComparer.Ordinal).SetEquals(intentAccountIds) &&
            effectiveItems.All(item => item is not null &&
                !string.IsNullOrWhiteSpace(item.AccountId) &&
                intentAccountIds.Contains(item.AccountId));
        var completed = effectiveItems.Count(IsCompletedCleaningOperationItem);
        var skipped = effectiveItems.Count(item => item.State == CleaningOperationItemState.Skipped);
        var failed = effectiveItems.Count(item => item.State == CleaningOperationItemState.Failed);
        var unconfirmed = effectiveItems.Count(item => item.State == CleaningOperationItemState.EffectUnconfirmed);
        var state = failed > 0 || skipped > 0 || unconfirmed > 0 || completed == 0
            ? CleaningOperationBatchState.Partial
            : CleaningOperationBatchState.Completed;
        var now = DateTimeOffset.UtcNow;
        var completedAt = now < admittedIntent.AdmittedAtUtc ? admittedIntent.AdmittedAtUtc : now;
        var batch = new CleaningOperationBatchRecord(
            admittedIntent.Id,
            admittedIntent.AdmittedAtUtc,
            completedAt,
            group.Id,
            group.Title,
            action.ActionKey,
            action.Label,
            state,
            requestedCount,
            completed,
            skipped,
            failed,
            effectiveItems)
        {
            // The group scope covers title/content provenance; exact action rows
            // catch per-sender actions whose item receipts omit some accounts.
            SourceAccountIds = sourceAccountScopeComplete ? groupAccountIds : null,
            UnconfirmedCount = unconfirmed
        };

        try
        {
            await cleaningOperationBatchStore.FinalizeAdmittedAsync(batch, cancellationToken);
            await RefreshCleaningOperationBatchProgressAsync(cancellationToken);
            await CheckCleanupOutcomeNotificationsAsync(
                suppressNotifications: true,
                cancellationToken);
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            CleaningOperationBatchSummary =
                "The cleanup action finished, but its private receipt or intent retirement is held until secure storage is restored.";
            AddAudit("TAPAL", "Cleaning receipt held", exception.GetType().Name);
        }
    }

    private static bool IsCompletedCleaningOperationItem(CleaningOperationBatchItem item) =>
        item.State is CleaningOperationItemState.QueuedForProviderReplay or CleaningOperationItemState.CompletedLocalOnly;

    private bool CanCancelLatestCleaningBatchReplay() =>
        !cleaningExactMoveActive && IsCleaningReplayCancellationAvailable;

    private bool CanPauseLatestCleaningBatchReplay() =>
        !cleaningExactMoveActive && IsCleaningReplayPauseAvailable;

    [RelayCommand(CanExecute = nameof(CanPauseLatestCleaningBatchReplay))]
    private Task PauseLatestCleaningBatchReplayAsync() =>
        StartCleaningReplayActionOwnedTask(PauseLatestCleaningBatchReplayCoreAsync);

    private async Task PauseLatestCleaningBatchReplayCoreAsync(CleaningOwnedFollowup owner)
    {
        if (cleaningExactMoveActive || !owner.IsCurrent) return;
        IReadOnlyList<CleaningOperationBatchRecord> batches;
        IReadOnlyList<CleaningOperationBatchActiveIntent> activeIntents;
        try
        {
            batches = await cleaningOperationBatchStore.ListRecentAsync(CancellationToken.None);
            if (!owner.IsCurrent) return;
            activeIntents = await cleaningOperationBatchStore.ListActiveIntentsAsync(CancellationToken.None);
            if (!owner.IsCurrent) return;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            if (owner.IsCurrent) HoldCleaningPrivateDocument(exception, "Cleaning Assistant replay not paused", () => owner.IsCurrent);
            return;
        }

        var activeIds = activeIntents.Select(intent => intent.Id).ToHashSet(StringComparer.Ordinal);
        var (latest, pausableById, currentSources) = await FindLatestCleaningReplayActionAsync(
            batches, activeIds, IsPausableCleaningOperation, CancellationToken.None,
            () => owner.IsCurrent);
        if (!owner.IsCurrent) return;
        if (latest is null)
        {
            if (!PublishCleaningReplayCanPause(false, () => owner.IsCurrent)) return;
            _ = SetStatusText("No Cleaning Assistant replay to pause", _ => owner.IsCurrent);
            return;
        }

        var pausedCount = 0;
        var currentCounts=latest.CurrentActionsReceipt is null?null:new CleaningSyncControlCounts(latest.CurrentActionsReceipt.Link.Actions);
        foreach(var target in CleaningReplayControlTargets(latest,pausableById,currentSources))
        {
            if(target.Current is { } source)
            {
                if(!owner.IsCurrent)return;
                var actual=await ChangeCurrentCleaningReplayAsync(source,OriginalCleaningReplayTransition.Pause);
                currentCounts!.Observe(actual);
                cleaningSyncControlLastCounts=currentCounts;
                if(actual.CleanupHeld || actual.Read?.Outcome==MailSubscriptionReplayControlOutcome.Unconfirmed ||
                    actual.Move?.Outcome==MailSubscriptionReplayControlOutcome.Unconfirmed)
                {HoldCleaningSyncControlDebt(actual,currentCounts,owner);break;}
                continue;
            }
            var witness=target.Legacy!;
            if (!owner.IsCurrent) return;
            var result = await ChangeCleaningReplayAsync(witness!, OriginalCleaningReplayTransition.Pause);
            if (result.Disposition == MessageMoveEffectDisposition.Committed) pausedCount++;
            if (result.Disposition == MessageMoveEffectDisposition.Unconfirmed || result.CleanupHeld)
                throw new InvalidOperationException(
                    "The original Cleaning replay pause needs review before another queue change.");
        }
        if(currentCounts is not null && owner.IsCurrent)
            PublishCleaningReplaySummary(currentCounts.Describe(OriginalCleaningReplayTransition.Pause),()=>owner.IsCurrent);


        if (!owner.IsCurrent) return;
        await RefreshOwnedBacklogAsync(owner, refreshRecovery: true);
        if (!owner.IsCurrent) return;
        await RefreshCleaningOperationBatchProgressAsync(
            CancellationToken.None, stillCurrent: () => owner.IsCurrent);
        if (!owner.IsCurrent) return;
        await CheckCleanupOutcomeNotificationsAsync(suppressNotifications: true, CancellationToken.None, owner);
        if (!owner.IsCurrent) return;
        if(currentCounts is not null)
        {
            SetStatusText(currentCounts.Describe(OriginalCleaningReplayTransition.Pause),_=>owner.IsCurrent);
            return;
        }
        if (!SetStatusText(pausedCount == 0
                ? "Cleaning Assistant replay changed before it could pause"
                : "Cleaning Assistant replay paused", _ => owner.IsCurrent)) return;
        if (!owner.IsCurrent) return;
        if (pausedCount > 0)
        {
            _ = AddAuditOwned(
                "User",
                "Cleaning Assistant replay paused",
                $"{pausedCount.ToString(CultureInfo.InvariantCulture)} queued provider item(s)",
                () => owner.IsCurrent);
        }
    }

    private bool CanResumeLatestCleaningBatchReplay() =>
        !cleaningExactMoveActive && AllowsAppEffect(TapalAppEffect.ImportOrCleanup) &&
        IsCleaningReplayResumeAvailable;

    [RelayCommand(CanExecute = nameof(CanResumeLatestCleaningBatchReplay))]
    private Task ResumeLatestCleaningBatchReplayAsync() =>
        StartCleaningReplayActionOwnedTask(ResumeLatestCleaningBatchReplayCoreAsync);

    private async Task ResumeLatestCleaningBatchReplayCoreAsync(CleaningOwnedFollowup owner)
    {
        if (cleaningExactMoveActive || !AllowsAppEffect(TapalAppEffect.ImportOrCleanup) || !owner.IsCurrent) return;
        IReadOnlyList<CleaningOperationBatchRecord> batches;
        IReadOnlyList<CleaningOperationBatchActiveIntent> activeIntents;
        try
        {
            batches = await cleaningOperationBatchStore.ListRecentAsync(CancellationToken.None);
            if (!owner.IsCurrent) return;
            activeIntents = await cleaningOperationBatchStore.ListActiveIntentsAsync(CancellationToken.None);
            if (!owner.IsCurrent) return;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            if (owner.IsCurrent) HoldCleaningPrivateDocument(exception, "Cleaning Assistant replay not resumed", () => owner.IsCurrent);
            return;
        }

        var activeIds = activeIntents.Select(intent => intent.Id).ToHashSet(StringComparer.Ordinal);
        var (latest, pausedById, currentSources) = await FindLatestCleaningReplayActionAsync(
            batches, activeIds,
            operation => operation.QueueStatus == "paused" && operation.IsPaused && operation.IdentityAvailable,
            CancellationToken.None, () => owner.IsCurrent);
        if (!owner.IsCurrent) return;
        if (latest is null)
        {
            if (!PublishCleaningReplayCanResume(false, () => owner.IsCurrent)) return;
            _ = SetStatusText("No paused Cleaning Assistant replay to resume", _ => owner.IsCurrent);
            return;
        }

        var resumedCount = 0;
        var currentCounts=latest.CurrentActionsReceipt is null?null:new CleaningSyncControlCounts(latest.CurrentActionsReceipt.Link.Actions);
        foreach(var target in CleaningReplayControlTargets(latest,pausedById,currentSources))
        {
            if(target.Current is { } source)
            {
                if(!owner.IsCurrent)return;
                var actual=await ChangeCurrentCleaningReplayAsync(source,OriginalCleaningReplayTransition.Resume);
                currentCounts!.Observe(actual);
                cleaningSyncControlLastCounts=currentCounts;
                if(actual.CleanupHeld || actual.Read?.Outcome==MailSubscriptionReplayControlOutcome.Unconfirmed ||
                    actual.Move?.Outcome==MailSubscriptionReplayControlOutcome.Unconfirmed)
                {HoldCleaningSyncControlDebt(actual,currentCounts,owner);break;}
                continue;
            }
            var witness=target.Legacy!;
            if (!owner.IsCurrent) return;
            var result = await ChangeCleaningReplayAsync(witness!, OriginalCleaningReplayTransition.Resume);
            if (result.Disposition == MessageMoveEffectDisposition.Committed) resumedCount++;
            if (result.Disposition == MessageMoveEffectDisposition.Unconfirmed || result.CleanupHeld)
                throw new InvalidOperationException(
                    "The original Cleaning replay resume needs review before another queue change.");
        }
        if(currentCounts is not null && owner.IsCurrent)
            PublishCleaningReplaySummary(currentCounts.Describe(OriginalCleaningReplayTransition.Resume),()=>owner.IsCurrent);


        if (!owner.IsCurrent) return;
        await RefreshOwnedBacklogAsync(owner, refreshRecovery: true);
        if (!owner.IsCurrent) return;
        await RefreshCleaningOperationBatchProgressAsync(
            CancellationToken.None, stillCurrent: () => owner.IsCurrent);
        if (!owner.IsCurrent) return;
        await CheckCleanupOutcomeNotificationsAsync(suppressNotifications: true, CancellationToken.None, owner);
        if (!owner.IsCurrent) return;
        if(currentCounts is not null)
        {
            SetStatusText(currentCounts.Describe(OriginalCleaningReplayTransition.Resume),_=>owner.IsCurrent);
            return;
        }
        if (!SetStatusText(resumedCount == 0
                ? "Cleaning Assistant replay changed before it could resume"
                : "Cleaning Assistant replay resumed", _ => owner.IsCurrent)) return;
        if (!owner.IsCurrent) return;
        if (resumedCount > 0)
        {
            _ = AddAuditOwned(
                "User",
                "Cleaning Assistant replay resumed",
                $"{resumedCount.ToString(CultureInfo.InvariantCulture)} queued provider item(s)",
                () => owner.IsCurrent);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelLatestCleaningBatchReplay))]
    private Task CancelLatestCleaningBatchReplayAsync() =>
        StartCleaningReplayActionOwnedTask(CancelLatestCleaningBatchReplayCoreAsync);

    private async Task CancelLatestCleaningBatchReplayCoreAsync(CleaningOwnedFollowup owner)
    {
        if (cleaningExactMoveActive || !owner.IsCurrent) return;
        IReadOnlyList<CleaningOperationBatchRecord> batches;
        IReadOnlyList<CleaningOperationBatchActiveIntent> activeIntents;
        try
        {
            batches = await cleaningOperationBatchStore.ListRecentAsync(CancellationToken.None);
            if (!owner.IsCurrent) return;
            activeIntents = await cleaningOperationBatchStore.ListActiveIntentsAsync(CancellationToken.None);
            if (!owner.IsCurrent) return;
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            if (owner.IsCurrent) HoldCleaningPrivateDocument(exception, "Cleaning Assistant replay not cancelled", () => owner.IsCurrent);
            return;
        }

        var activeIds = activeIntents.Select(intent => intent.Id).ToHashSet(StringComparer.Ordinal);
        var (latest, cancellableById, currentSources) = await FindLatestCleaningReplayActionAsync(
            batches, activeIds, IsCancellableCleaningOperation, CancellationToken.None,
            () => owner.IsCurrent);
        if (!owner.IsCurrent) return;
        if (latest is null)
        {
            if (!PublishCleaningReplayCanCancel(false, () => owner.IsCurrent)) return;
            if (!PublishCleaningBatchSummary(
                    "No queued Cleaning Assistant replay operations are available to cancel.",
                    () => owner.IsCurrent)) return;
            _ = SetStatusText("No Cleaning Assistant replay to cancel", _ => owner.IsCurrent);
            return;
        }

        var headlineStartVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        var cancelledIds = new HashSet<string>(StringComparer.Ordinal);
        var currentCounts=latest.CurrentActionsReceipt is null?null:new CleaningSyncControlCounts(latest.CurrentActionsReceipt.Link.Actions);
        foreach(var target in CleaningReplayControlTargets(latest,cancellableById,currentSources))
        {
            if(target.Current is { } source)
            {
                if(!owner.IsCurrent)return;
                var actual=await ChangeCurrentCleaningReplayAsync(source,OriginalCleaningReplayTransition.Cancel);
                currentCounts!.Observe(actual);
                cleaningSyncControlLastCounts=currentCounts;
                if(actual.CleanupHeld || actual.Read?.Outcome==MailSubscriptionReplayControlOutcome.Unconfirmed ||
                    actual.Move?.Outcome==MailSubscriptionReplayControlOutcome.Unconfirmed)
                {HoldCleaningSyncControlDebt(actual,currentCounts,owner);break;}
                continue;
            }
            var witness=target.Legacy!;
            if (!owner.IsCurrent) return;
            var result = await ChangeCleaningReplayAsync(witness!, OriginalCleaningReplayTransition.Cancel);
            if (result.Disposition == MessageMoveEffectDisposition.Committed &&
                string.Equals(result.CancelledOriginalQueueOperationId, witness!.QueueOperationId,
                    StringComparison.Ordinal))
                cancelledIds.Add(witness.QueueOperationId);
            if (result.Disposition == MessageMoveEffectDisposition.Unconfirmed || result.CleanupHeld)
                throw new InvalidOperationException(
                    "The original Cleaning cancellation needs review; a known queue change remains retained.");
        }
        if(currentCounts is not null && owner.IsCurrent)
            PublishCleaningReplaySummary(currentCounts.Describe(OriginalCleaningReplayTransition.Cancel),()=>owner.IsCurrent);

        if (!owner.IsCurrent) return;
        if (cancelledIds.Count == 0 && currentCounts is null)
        {
            await RefreshCleaningOperationBatchProgressAsync(
                CancellationToken.None, stillCurrent: () => owner.IsCurrent);
            if (!owner.IsCurrent) return;
            if (!PublishCleaningBatchSummary(
                    "Cleaning replay changed before it could be cancelled; review Diagnostics.",
                    () => owner.IsCurrent)) return;
            _ = SetStatusText("Cleaning replay was not cancelled", _ => owner.IsCurrent);
            return;
        }
        // The final admitted batch is immutable. Its current replay projection
        // derives from the exact original queue status, never a replacement
        // history document with a revised result or timestamp. Reuse the
        // exact summaries already read by this owned progress refresh; a
        // separate read before it could leave a known Cancel visually stale.
        if (!owner.IsCurrent) return;
        await RefreshOwnedBacklogAsync(owner, refreshRecovery: true);
        if (!owner.IsCurrent) return;
        var (progressRevision, currentReplay) =
            await RefreshCleaningOperationBatchProgressAsync(
                CancellationToken.None, latest.Id, () => owner.IsCurrent);
        if (!owner.IsCurrent) return;
        await CheckCleanupOutcomeNotificationsAsync(
            suppressNotifications: true,
            CancellationToken.None, owner);
        if (!owner.IsCurrent) return;
        if(currentCounts is not null)
        {
            SetStatusText(currentCounts.Describe(OriginalCleaningReplayTransition.Cancel),next=>
                owner.IsCurrent && progressRevision==Volatile.Read(ref cleaningOperationProgressRequestRevision) &&
                next==unchecked(headlineStartVersion+1));
            return;
        }
        var currentlyCancelledIds = currentReplay
            .Where(operation => operation.IdentityAvailable &&
                operation.QueueStatus == "cancelled")
            .Select(operation => operation.Id)
            .ToHashSet(StringComparer.Ordinal);
        var remainingProviderReplay = CleaningReplayMoveItems(latest).Any(item =>
            item.State == CleaningOperationItemState.QueuedForProviderReplay &&
            (item.OriginalReplayWitness is not { } witness ||
             !string.Equals(item.QueueOperationId, witness.QueueOperationId,
                 StringComparison.Ordinal) ||
             !currentlyCancelledIds.Contains(witness.QueueOperationId)));
        var status = remainingProviderReplay
            ? "Cleaning Assistant replay partially cancelled"
            : "Cleaning Assistant replay cancelled";
        // Another Cleaning projection or unrelated status setter can replace
        // this command while callbacks run. Do not overwrite its newer text.
        bool CurrentProjection() => owner.IsCurrent &&
            progressRevision == Volatile.Read(ref cleaningOperationProgressRequestRevision);
        SetStatusText(status, next =>
            CurrentProjection() && next == unchecked(headlineStartVersion + 1));
        if (!owner.IsCurrent) return;
        _ = AddAuditOwned(
            "User",
            CurrentProjection() ? status : "Cleaning Assistant replay cancellation recorded",
            $"{latest.Id}: {cancelledIds.Count.ToString(CultureInfo.InvariantCulture)} item(s)",
            () => owner.IsCurrent);
    }

    private async Task<bool> HasCurrentCleaningGroupAccountRowAsync(
        CleaningGroupViewModel group,
        string accountId,
        CancellationToken cancellationToken)
    {
        // A protected-only account still belongs to the group. This check does
        // not reuse the action resolver, which intentionally filters to eligible
        // rows before a provider mutation.
        foreach (var messageId in group.MessageIds.Distinct(StringComparer.Ordinal))
        {
            var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
            if (message is not null &&
                string.Equals(message.Summary.AccountId, accountId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private async Task<IReadOnlyList<MessageRowViewModel>> ResolveCleaningGroupRowsAsync(
        CleaningGroupViewModel group,
        CancellationToken cancellationToken)
    {
        var rows = new List<MessageRowViewModel>();
        var targetMessageIds = group.EligibleMessageIds.Count > 0
            ? group.EligibleMessageIds
            : group.MessageIds;
        foreach (var messageId in targetMessageIds.Distinct(StringComparer.Ordinal))
        {
            var message = await queryService.ReadMessageAsync(messageId, cancellationToken);
            if (message is null)
            {
                continue;
            }

            rows.Add(new MessageRowViewModel(message.Summary, RefreshSelectionState));
        }

        return rows;
    }

    private async Task<(int Completed, IReadOnlyList<CleaningOperationBatchItem> Items)> ApplyCleaningRowsLabelAsync(
        IReadOnlyList<MessageRowViewModel> rows,
        LabelCategoryTargetViewModel target)
    {
        if (!CanMutateMessages(rows, independentlyOwnedCleaningScope: true)) return (0, []);
        BeginBulkAction("Cleaning Assistant label", rows.Count);
        var completed = 0;
        var items = new List<CleaningOperationBatchItem>();
        foreach (var row in rows)
        {
            try
            {
                var targetForAccount = await ResolveCleaningLabelAsync(row.AccountId, target, CancellationToken.None);
                if (targetForAccount is null)
                {
                    items.Add(new CleaningOperationBatchItem(
                        row.Id,
                        row.AccountId,
                        nameof(MessageOperationKind.ApplyLabel),
                        CleaningOperationItemState.Skipped,
                        "No matching label/category exists for this account.",
                        null));
                    continue;
                }

                var labels = await queryService.ListMessageLabelsAsync(row.Id, CancellationToken.None);
                if (labels.Any(label => string.Equals(label.Id, targetForAccount.Id, StringComparison.Ordinal)))
                {
                    items.Add(new CleaningOperationBatchItem(
                        row.Id,
                        row.AccountId,
                        nameof(MessageOperationKind.ApplyLabel),
                        CleaningOperationItemState.Skipped,
                        "Message already has the selected label/category.",
                        null));
                    continue;
                }

                var operationId = await ChangeRowLabelAsync(row, targetForAccount.Id,
                    targetForAccount.ProviderPath, targetForAccount.Name, apply: true);
                var itemState = operationId is not null
                    ? CleaningOperationItemState.QueuedForProviderReplay
                    : CleaningOperationItemState.CompletedLocalOnly;
                var detail = operationId is not null
                    ? "Applied label/category locally and queued provider replay."
                    : !string.IsNullOrWhiteSpace(targetForAccount.ProviderPath)
                        ? "Applied label/category locally; selected provider does not support label/category replay."
                        : "Applied label/category locally.";

                items.Add(new CleaningOperationBatchItem(
                    row.Id,
                    row.AccountId,
                    nameof(MessageOperationKind.ApplyLabel),
                    itemState,
                    detail,
                    operationId));
                AddAudit("User", "Cleaning Assistant label", "One label/category on one message");
                completed++;
                UpdateBulkAction("Cleaning Assistant label", completed, rows.Count);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                items.Add(new CleaningOperationBatchItem(
                    row.Id,
                    row.AccountId,
                    nameof(MessageOperationKind.ApplyLabel),
                    CleaningOperationItemState.Failed,
                    exception.Message,
                    null));
            }
            catch (Exception)
            {
                items.Add(new CleaningOperationBatchItem(
                    row.Id,
                    row.AccountId,
                    nameof(MessageOperationKind.ApplyLabel),
                    CleaningOperationItemState.EffectUnconfirmed,
                    "Label outcome could not be confirmed. Refresh the message before retrying.",
                    null));
            }
        }

        CompleteBulkAction("Cleaning Assistant label", completed, rows.Count, undoAvailable: false);
        return (completed, items);
    }

    private enum SenderBatchEffectState
    {
        HeldBeforeEffect,
        NoEligibleSender,
        PartiallyAcknowledged,
        AllAcknowledged,
        OutcomeUncertain
    }

    private sealed record SenderBatchOutcome(
        int Completed,
        IReadOnlyList<CleaningOperationBatchItem> Items,
        bool Reloaded,
        SenderBatchEffectState EffectState,
        long MutationRevision)
    {
        public bool CanContinueMailMove =>
            EffectState == SenderBatchEffectState.AllAcknowledged &&
            Reloaded && Completed > 0;

        public static SenderBatchOutcome Held { get; } =
            new(0, [], false, SenderBatchEffectState.HeldBeforeEffect, 0);
    }

    private sealed record SenderBatchInput(
        string Id, string AccountId, string Email, string DisplayName);

    private static SenderBatchInput[] PrepareSenderBatchInputs(
        IReadOnlyList<MessageRowViewModel> rows) => rows
        .Select(row => new SenderBatchInput(
            row.Id, row.AccountId,
            SenderPreferenceService.NormalizeEmail(row.Sender), row.Sender))
        .GroupBy(sender => sender.Email, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.First())
        .ToArray();

    private Task<SenderBatchOutcome> SaveCleaningGroupSenderPreferencesAsync(
        IReadOnlyList<MessageRowViewModel> rows,
        SenderPreferenceKind kind) =>
        StartSenderSettingsMutationAsync(
            owner => SaveCleaningGroupSenderPreferencesCoreAsync(rows, kind, owner),
            SenderBatchOutcome.Held,
            requiresLiveView: true);

    private async Task<SenderBatchOutcome> SaveCleaningGroupSenderPreferencesCoreAsync(
        IReadOnlyList<MessageRowViewModel> rows,
        SenderPreferenceKind kind,
        SenderSettingsMutationOwner senderOwner)
    {
        if (!CanMutateMessages(rows, independentlyOwnedCleaningScope: true)) return SenderBatchOutcome.Held;
        var expectedGroup = SelectedCleaningGroup;
        var expectedAction = SelectedCleaningAction;
        var selectionRevision = cleaningGroupActionSelectionRevision;
        var senders = PrepareSenderBatchInputs(rows);
        return await SavePreparedSenderBatchAsync(senders, kind, senderOwner,
            () => ReferenceEquals(expectedGroup, SelectedCleaningGroup) &&
                ReferenceEquals(expectedAction, SelectedCleaningAction) &&
                selectionRevision == cleaningGroupActionSelectionRevision);
    }

    private async Task<SenderBatchOutcome> SavePreparedSenderBatchAsync(
        IReadOnlyList<SenderBatchInput> senders,
        SenderPreferenceKind kind,
        SenderSettingsMutationOwner senderOwner,
        Func<bool> ownsCleaningSelection)
    {

        var operationName = kind == SenderPreferenceKind.Safe ? "SafeSender" : "BlockSender";
        var savedDetail = kind == SenderPreferenceKind.Safe
            ? "Saved sender to local safe-sender preferences."
            : "Saved sender to local blocked-sender preferences.";
        var status = kind == SenderPreferenceKind.Safe ? "Marked safe" : "Blocked";
        var auditAction = kind == SenderPreferenceKind.Safe ? "Safe sender saved" : "Blocked sender saved";

        var admitted = false;
        var admissionTurn = await PublishSenderSettingsOnActorAsync(() =>
        {
            if (!OwnsSenderSettingsMutation(senderOwner) ||
                !ownsCleaningSelection()) return;
            admitted = true;
        });
        if (!admissionTurn || !admitted) return SenderBatchOutcome.Held;
        var completed = 0;
        var uncertain = 0;
        var ineligible = 0;
        var items = new List<CleaningOperationBatchItem>();
        foreach (var sender in senders)
        {
            if (string.IsNullOrWhiteSpace(sender.Email))
            {
                ineligible++;
                items.Add(new CleaningOperationBatchItem(
                    sender.Id,
                    sender.AccountId,
                    operationName,
                    CleaningOperationItemState.Skipped,
                    "Sender address could not be normalized.",
                    null));
                continue;
            }

            try
            {
                await senderPreferenceService.SavePreferenceAsync(
                    sender.Email,
                    sender.DisplayName,
                    kind,
                    $"Saved as {kind.ToString().ToLowerInvariant()} from Cleaning Assistant",
                    CancellationToken.None);
                items.Add(new CleaningOperationBatchItem(
                    sender.Id,
                    sender.AccountId,
                    operationName,
                    CleaningOperationItemState.CompletedLocalOnly,
                    savedDetail,
                    null));
                completed++;
            }
            catch (Exception exception)
            {
                uncertain++;
                items.Add(new CleaningOperationBatchItem(
                    sender.Id,
                    sender.AccountId,
                    operationName,
                    exception is ArgumentException or InvalidOperationException
                        ? CleaningOperationItemState.Failed
                        : CleaningOperationItemState.EffectUnconfirmed,
                    "Sender choice outcome could not be confirmed. Refresh sender choices before retrying.",
                    null));
                continue;
            }

            // The encrypted write has already been acknowledged. A progress
            // observer fault cannot turn that saved row into a failed item.
            var progress = completed;
            var progressPublished = await PublishSenderSettingsOnActorAsync(() =>
            {
                AddAudit("User", auditAction, "One sender preference");
                if (OwnsSenderSettingsMutation(senderOwner))
                    TryPublishSenderPreferenceStatus(senderOwner,
                        $"{progress.ToString(CultureInfo.InvariantCulture)}/{senders.Count.ToString(CultureInfo.InvariantCulture)} sender choices saved from Cleaning Assistant.");
            });
            if (!progressPublished && senderOwner.Mutation == senderSettingsMutationRevision)
                await HoldSenderSettingsViewAsync(mutationOwner: senderOwner.Mutation,
                    preserveLaterAuthenticatedRead: true);
        }

        var loaded = await ReloadSenderPreferencesAsync(CancellationToken.None, senderOwner.Mutation);
        await PublishSenderSettingsMutationResultAsync(senderOwner, loaded, () =>
        {
            if (!loaded || !OwnsSenderSettingsMutation(senderOwner)) return;
            TryPublishSenderPreferenceStatus(senderOwner, completed == 0
                ? "No sender addresses found in cleanup group."
                : $"{status} {completed.ToString(CultureInfo.InvariantCulture)} sender(s) from Cleaning Assistant.");
        });
        var effectState = uncertain > 0
            ? completed > 0
                ? SenderBatchEffectState.PartiallyAcknowledged
                : SenderBatchEffectState.OutcomeUncertain
            : completed == 0 || ineligible > 0
                ? completed > 0
                    ? SenderBatchEffectState.PartiallyAcknowledged
                    : SenderBatchEffectState.NoEligibleSender
                : SenderBatchEffectState.AllAcknowledged;
        return new SenderBatchOutcome(completed, items.ToArray(), loaded, effectState,
            senderOwner.Mutation);
    }
}
