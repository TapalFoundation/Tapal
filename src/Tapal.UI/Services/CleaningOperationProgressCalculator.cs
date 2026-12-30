using System.Globalization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record CleaningOperationProgress(
    int TotalItems,
    int LocalOnly,
    int ProviderResolved,
    int ProviderReady,
    int UserPaused,
    int ProviderPaused,
    int ProviderNeedsReview,
    int ProviderConflicts,
    int ProviderUntracked,
    int Skipped,
    int Failed,
    int Cancelled,
    DateTimeOffset? NextRetryAtUtc)
{
    public static CleaningOperationProgress Empty { get; } =
        new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);

    public int Unconfirmed { get; init; }

    // Descriptive current-action projection; these values grant no replay or
    // notification permission. Messages and selected action legs are distinct.
    public bool UsesCurrentActionRows { get; init; }
    public bool CurrentActionReceiptObserved { get; init; }
    public bool CleanupHeld { get; init; }
    public int ReadLegs { get; init; }
    public int MoveLegs { get; init; }
    public int ReadLocalAcknowledged { get; init; }
    public int MoveOutcomeRecorded { get; init; }
    public int MovePending { get; init; }
    public int MoveNeedsReview { get; init; }
    public int ReadProviderAcknowledged { get; init; }
    public int ReadProviderAwaitingStatus { get; init; }
    public int ReadSyncCancelled { get; init; }
    public string CurrentActionDetail =>
        $"{TotalItems.ToString(CultureInfo.InvariantCulture)} messages" +
        (ReadLegs > 0 ? $" · Read {ReadLegs.ToString(CultureInfo.InvariantCulture)}" : string.Empty) +
        (MoveLegs > 0 ? $" · Move {MoveLegs.ToString(CultureInfo.InvariantCulture)}" : string.Empty) + ". " +
        (ReadLegs > 0
            ? $"Read: {ReadLocalAcknowledged.ToString(CultureInfo.InvariantCulture)} confirmed here, " +
              $"{ReadProviderAcknowledged.ToString(CultureInfo.InvariantCulture)} confirmed by email service, " +
              $"{ReadProviderAwaitingStatus.ToString(CultureInfo.InvariantCulture)} awaiting confirmation" +
              (ReadSyncCancelled > 0 ? $", {ReadSyncCancelled.ToString(CultureInfo.InvariantCulture)} sync cancelled. " : ". ")
            : string.Empty) +
        (MoveLegs > 0
            ? $"Move: {MoveOutcomeRecorded.ToString(CultureInfo.InvariantCulture)} recorded, " +
              $"{MovePending.ToString(CultureInfo.InvariantCulture)} waiting, " +
              $"{MoveNeedsReview.ToString(CultureInfo.InvariantCulture)} needing review. "
            : string.Empty) +
        (Unconfirmed > 0 ? $"{Unconfirmed.ToString(CultureInfo.InvariantCulture)} message result(s) are unconfirmed. " : string.Empty) +
        (CleanupHeld ? "Some work still needs attention. Review the saved results before trying again. " : string.Empty) +
        (!CurrentActionReceiptObserved || !CorrelationComplete ? "Latest sync status is unavailable. Saved results are kept. " : string.Empty) +
        "Sync controls affect only eligible queued work; saved mail changes are kept.";

    // False only when a retained batch cannot be correlated as a whole.
    // Local acknowledgements remain facts, but no provider outcome is inferred.
    public bool CorrelationComplete { get; init; } = true;

    public bool IsVisible => TotalItems > 0;

    public int ReviewCount => ProviderNeedsReview + ProviderUntracked + Failed + Unconfirmed;

    public int AttentionCount => ReviewCount + ProviderConflicts;

    public int ResolvedCount => LocalOnly + ProviderResolved + Skipped + Failed + Cancelled;

    public double ProgressValue =>
        TotalItems <= 0 ? 0 : Math.Clamp((double)ResolvedCount / TotalItems, 0, 1);

    public string RecoveryLabel
    {
        get
        {
            if (UsesCurrentActionRows)
                return CurrentActionDetail;
            if (!IsVisible)
            {
                return "Next: no provider replay is tracked for this cleanup batch.";
            }

            if (!CorrelationComplete)
            {
                return "Next: exact provider replay status is unavailable for this batch. Review its retained local receipt; no queue control or outcome alert was inferred.";
            }

            if (Unconfirmed > 0)
            {
                return $"Next: review {Unconfirmed.ToString(CultureInfo.InvariantCulture)} unconfirmed cleanup effect(s) in Cleaning Assistant history. Do not repeat the action until its result is confirmed.";
            }

            if (Cancelled == TotalItems || (Cancelled > 0 && ProviderReady == 0 && UserPaused == 0 && ProviderPaused == 0 && AttentionCount == 0))
            {
                return Cancelled == 1
                    ? "Next: provider replay was cancelled for 1 item; run a new cleanup decision if changes are still needed."
                    : $"Next: provider replay was cancelled for {Cancelled.ToString(CultureInfo.InvariantCulture)} item(s); run a new cleanup decision if changes are still needed.";
            }

            if (ProviderConflicts > 0)
            {
                var remaining = ProviderReady > 0
                    ? $" {ProviderReady.ToString(CultureInfo.InvariantCulture)} unaffected item(s) can still replay on the next sync."
                    : string.Empty;
                return $"Next: review and dismiss {ProviderConflicts.ToString(CultureInfo.InvariantCulture)} provider conflict(s) in Settings > Diagnostics.{remaining}";
            }

            if (ReviewCount > 0)
            {
                return ProviderReady > 0
                    ? $"Next: review {ReviewCount.ToString(CultureInfo.InvariantCulture)} item(s) in Diagnostics; {ProviderReady.ToString(CultureInfo.InvariantCulture)} item(s) can still replay on the next sync."
                    : $"Next: review {ReviewCount.ToString(CultureInfo.InvariantCulture)} failed or untracked item(s) in Settings > Diagnostics before retrying.";
            }

            if (UserPaused > 0)
            {
                return UserPaused == 1
                    ? "Next: 1 provider replay item is paused by you. Resume it when you are ready, or cancel it before provider processing starts."
                    : $"Next: {UserPaused.ToString(CultureInfo.InvariantCulture)} provider replay item(s) are paused by you. Resume them when you are ready, or cancel them before provider processing starts.";
            }

            if (ProviderReady > 0)
            {
                return $"Next: {ProviderReady.ToString(CultureInfo.InvariantCulture)} provider replay item(s) are ready for the next sync.";
            }

            if (ProviderPaused > 0)
            {
                return NextRetryAtUtc is null
                    ? $"Next: {ProviderPaused.ToString(CultureInfo.InvariantCulture)} provider item(s) are paused by retry policy and will resume after the scheduled window."
                    : $"Next: {ProviderPaused.ToString(CultureInfo.InvariantCulture)} provider item(s) are paused; earliest retry is {NextRetryAtUtc.Value.LocalDateTime:MMM d, HH:mm}.";
            }

            if (ResolvedCount >= TotalItems)
            {
                return "Next: all tracked cleanup replay work is resolved; audit and batch history remain available.";
            }

            return "Next: waiting for provider replay status to refresh.";
        }
    }

    public string ShortDetail => UsesCurrentActionRows ? CurrentActionDetail : !IsVisible
        ? string.Empty
        : $"Replay: {ResolvedCount.ToString(CultureInfo.InvariantCulture)}/{TotalItems.ToString(CultureInfo.InvariantCulture)} resolved; " +
          $"{ProviderReady.ToString(CultureInfo.InvariantCulture)} ready, " +
          $"{UserPaused.ToString(CultureInfo.InvariantCulture)} user-paused, " +
          $"{ProviderPaused.ToString(CultureInfo.InvariantCulture)} paused, " +
          $"{ProviderConflicts.ToString(CultureInfo.InvariantCulture)} conflict, " +
          $"{ReviewCount.ToString(CultureInfo.InvariantCulture)} review." +
          (Unconfirmed > 0
              ? $" {Unconfirmed.ToString(CultureInfo.InvariantCulture)} effect(s) unconfirmed."
              : string.Empty);

    public string Detail => UsesCurrentActionRows ? CurrentActionDetail : !IsVisible
        ? "No Cleaning Assistant provider replay tracked yet."
        : $"Replay progress: {ResolvedCount.ToString(CultureInfo.InvariantCulture)}/{TotalItems.ToString(CultureInfo.InvariantCulture)} item(s) resolved; " +
          $"{ProviderResolved.ToString(CultureInfo.InvariantCulture)} provider replayed, " +
          $"{LocalOnly.ToString(CultureInfo.InvariantCulture)} local-only, " +
          $"{ProviderReady.ToString(CultureInfo.InvariantCulture)} ready, " +
          $"{UserPaused.ToString(CultureInfo.InvariantCulture)} paused by user, " +
          $"{ProviderPaused.ToString(CultureInfo.InvariantCulture)} paused for retry, " +
          $"{ProviderConflicts.ToString(CultureInfo.InvariantCulture)} provider conflict(s), " +
          $"{ReviewCount.ToString(CultureInfo.InvariantCulture)} needs review, " +
          $"{Skipped.ToString(CultureInfo.InvariantCulture)} skipped, " +
          $"{Cancelled.ToString(CultureInfo.InvariantCulture)} cancelled. " +
          (Unconfirmed > 0
              ? $"{Unconfirmed.ToString(CultureInfo.InvariantCulture)} effect(s) unconfirmed. "
              : string.Empty) +
          RecoveryLabel;
}

internal sealed record CurrentActionProgressRowSnapshot(
    long Ordinal, MailSubscriptionReadLocalOutcome? ReadOutcome, bool ReadCleanup, bool ReadProviderCleanup,
    bool ReadPhysicalKnown, string? ReadQueueId, bool ReadWitnessMatches,
    MailSubscriptionReadProviderObservation? ReadProviderObservation, bool ReadTerminalKnown, bool ReadRetirementKnown,
    CleaningOperationItemState? MoveState, string? MoveQueueId, string? MoveWitnessQueueId);
internal sealed record CurrentActionProgressSnapshot(MailSubscriptionCurrentActions Actions,
    IReadOnlyList<CurrentActionProgressRowSnapshot> Rows, bool CleanupHeld);

public static class CleaningOperationProgressCalculator
{
    public static CleaningOperationProgress Build(
        CleaningOperationBatchRecord? batch,
        IReadOnlyList<QueuedMailOperation> operations,
        DateTimeOffset nowUtc) =>
        BuildFromSummaries(batch, operations.Select(QueuedMailOperationSummary.FromOperation).ToArray(), nowUtc);

    public static CleaningOperationProgress BuildFromSummaries(
        CleaningOperationBatchRecord? batch,
        IReadOnlyList<QueuedMailOperationSummary> operationSummaries,
        DateTimeOffset nowUtc)
    {
        if (batch is null)
        {
            return CleaningOperationProgress.Empty;
        }

        if (batch.CurrentActionsReceipt is not null)
            return BuildCurrentActionsFromSummaries(batch, operationSummaries, nowUtc, receiptObserved: false);
        var operations = Index(operationSummaries);
        Span<int> counts = stackalloc int[12];
        counts.Clear();
        DateTimeOffset? retry = null;
        foreach (var item in batch.Items)
        {
            var observed = ObserveMove(item, operations, nowUtc);
            counts[(int)observed.State]++;
            IncludeRetry(ref retry, observed.Retry);
        }
        return Count(counts, batch.Items.Count, retry);
    }

    internal static CurrentActionProgressSnapshot CaptureCurrentActionProgress(CleaningOperationBatchRecord batch)
    {
        if (!OriginalCleaningBatchPolicy.IsValidCurrentActionsBatch(batch))
            throw new InvalidDataException("The saved current-action result is unavailable.");
        var source=batch.CurrentActionsReceipt!;
        var rows=new CurrentActionProgressRowSnapshot[source.Rows.Count];
        for(var at=0;at<rows.Length;at++)
        {
            var row=source.Rows[at];var read=row.Read;
            rows[at]=new(row.Ordinal,read?.LocalOutcome,read?.CleanupHeld ?? false,read?.ProviderCleanupHeld ?? false,
                read?.PhysicalSettlementKnown ?? true,read?.QueueOperationId,
                read?.OriginalWitness is { } witness && witness.QueueOperationId==read.QueueOperationId,
                read?.ProviderObservation,read?.ProviderTerminalKnown ?? false,read?.ProviderRetirementKnown ?? false,
                row.Move?.State,row.Move?.QueueOperationId,row.Move?.OriginalReplayWitness?.QueueOperationId);
        }
        return new(source.Link.Actions,rows,batch.CleanupHeld);
    }

    internal static CleaningOperationProgress BuildCurrentActionsFromSummaries(
        CleaningOperationBatchRecord batch,IReadOnlyList<QueuedMailOperationSummary> summaries,DateTimeOffset nowUtc,bool receiptObserved) =>
        OriginalCleaningBatchPolicy.IsValidCurrentActionsBatch(batch)
            ? BuildCurrentActionProgress(CaptureCurrentActionProgress(batch),summaries,nowUtc,receiptObserved,exactReadSummaries:false)
            : CleaningOperationProgress.Empty with { UsesCurrentActionRows=true,CorrelationComplete=false };

    internal static CleaningOperationProgress BuildCurrentActionProgress(CurrentActionProgressSnapshot snapshot,
        IReadOnlyList<QueuedMailOperationSummary> summaries,DateTimeOffset nowUtc,bool receiptObserved,bool exactReadSummaries)
    {
        var operations=Index(summaries);Span<int> counts=stackalloc int[12];counts.Clear();
        var reads=0;var moves=0;var readLocal=0;var acknowledged=0;var awaiting=0;var readCancelled=0;
        var moveRecorded=0;var movePending=0;var moveReview=0;var cleanup=snapshot.CleanupHeld;
        DateTimeOffset? retry=null;
        foreach(var row in snapshot.Rows)
        {
            var local=OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(snapshot.Actions,row.ReadOutcome,row.MoveState,
                row.ReadCleanup,providerCleanupHeld:row.ReadProviderCleanup);
            var rowCleanup=local.CleanupHeld || (row.ReadOutcome is MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead) && !row.ReadPhysicalKnown;
            cleanup|=rowCleanup;
            if(row.ReadOutcome.HasValue)reads++;if(row.MoveState.HasValue)moves++;
            if(row.ReadOutcome is MailSubscriptionReadLocalOutcome.Committed or MailSubscriptionReadLocalOutcome.AlreadyRead)readLocal++;
            var readAck=receiptObserved && row.ReadWitnessMatches && row.ReadTerminalKnown && (row.ReadProviderObservation is
                MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead);
            if(readAck)acknowledged++;
            var readState=ReplayState.LocalOnly;
            if(row.ReadQueueId is { } readId)
            {
                if(exactReadSummaries && operations.TryGetValue(readId,out var operation) && operation.Kind==MessageOperationKind.MarkRead && operation.IdentityAvailable)
                {
                    if(operation.QueueStatus=="cancelled") {readState=ReplayState.Cancelled;readCancelled++;}
                    else if(operation.QueueStatus=="completed")
                        readState=readAck && row.ReadRetirementKnown && row.ReadPhysicalKnown && !rowCleanup
                            ?ReplayState.ProviderResolved:ReplayState.NeedsReview;
                    else {var observed=ObserveQueueStatus(operation,nowUtc);readState=observed.State;IncludeRetry(ref retry,observed.Retry);}
                }
                else readState=ReplayState.Untracked;
                if(!readAck && readState!=ReplayState.Cancelled)awaiting++;
                if(row.ReadProviderObservation is MailSubscriptionReadProviderObservation.Held or MailSubscriptionReadProviderObservation.Unconfirmed)
                    readState=ReplayState.NeedsReview;
            }
            var move=row.MoveState is null?(ReplayState.LocalOnly,(DateTimeOffset?)null):
                ObserveMoveState(row.MoveState.Value,row.MoveQueueId,row.MoveWitnessQueueId,operations,nowUtc);
            if(row.MoveState.HasValue)
            {
                if(move.Item1 is ReplayState.LocalOnly or ReplayState.ProviderResolved or ReplayState.Skipped or ReplayState.Cancelled or ReplayState.Failed)moveRecorded++;
                else if(move.Item1 is ReplayState.Ready or ReplayState.UserPaused or ReplayState.ProviderPaused)movePending++;
                else moveReview++;
            }
            IncludeRetry(ref retry,move.Item2);
            var state=local.Unconfirmed?ReplayState.Unconfirmed:rowCleanup?ReplayState.NeedsReview:
                local.Failed?ReplayState.Failed:local.Skipped?row.MoveState==CleaningOperationItemState.Cancelled?ReplayState.Cancelled:ReplayState.Skipped:
                (ReplayState)Math.Max((int)readState,(int)move.Item1);
            counts[(int)state]++;
        }
        return Count(counts,snapshot.Rows.Count,retry) with
        {
            UsesCurrentActionRows=true,CurrentActionReceiptObserved=receiptObserved,CorrelationComplete=receiptObserved,CleanupHeld=cleanup,
            ReadLegs=reads,MoveLegs=moves,ReadLocalAcknowledged=readLocal,ReadProviderAcknowledged=acknowledged,
            ReadProviderAwaitingStatus=awaiting,ReadSyncCancelled=readCancelled,
            MoveOutcomeRecorded=moveRecorded,MovePending=movePending,MoveNeedsReview=moveReview
        };
    }

    // One classifier for genuine existing Move items, shared by old batches
    // and the Move leg of the new row graph. Read never becomes a Move DTO.
    private enum ReplayState
    { LocalOnly, ProviderResolved, Skipped, Cancelled, Ready, ProviderPaused, UserPaused,
      Conflict, NeedsReview, Untracked, Failed, Unconfirmed }

    private static Dictionary<string, QueuedMailOperationSummary> Index(IReadOnlyList<QueuedMailOperationSummary> summaries) =>
        summaries.GroupBy(value => value.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    private static (ReplayState State, DateTimeOffset? Retry) ObserveMove(CleaningOperationBatchItem item,
        IReadOnlyDictionary<string,QueuedMailOperationSummary> operations,DateTimeOffset nowUtc) =>
        ObserveMoveState(item.State,item.QueueOperationId,item.OriginalReplayWitness?.QueueOperationId,operations,nowUtc);

    private static (ReplayState State,DateTimeOffset? Retry) ObserveMoveState(CleaningOperationItemState state,
        string? queueId,string? witnessQueueId,IReadOnlyDictionary<string,QueuedMailOperationSummary> operations,DateTimeOffset nowUtc)
    {
        switch(state)
        {
            case CleaningOperationItemState.CompletedLocalOnly:return(ReplayState.LocalOnly,null);
            case CleaningOperationItemState.Skipped:return(ReplayState.Skipped,null);
            case CleaningOperationItemState.Failed:return(ReplayState.Failed,null);
            case CleaningOperationItemState.Cancelled:return(ReplayState.Cancelled,null);
            case CleaningOperationItemState.EffectUnconfirmed:return(ReplayState.Unconfirmed,null);
            case CleaningOperationItemState.QueuedForProviderReplay:
                if(witnessQueueId is null || queueId!=witnessQueueId)return(ReplayState.Untracked,null);
                return operations.TryGetValue(witnessQueueId,out var operation) && operation.IdentityAvailable
                    ?ObserveQueueStatus(operation,nowUtc):(ReplayState.NeedsReview,null);
            default:return(ReplayState.NeedsReview,null);
        }
    }

    private static (ReplayState State,DateTimeOffset? Retry) ObserveQueueStatus(QueuedMailOperationSummary operation,DateTimeOffset nowUtc)
    {
        if(operation.QueueStatus=="completed")return(ReplayState.ProviderResolved,null);
        if(operation.QueueStatus=="cancelled")return(ReplayState.Cancelled,null);
        if(operation.QueueStatus is not("send_undo_hold" or "pending" or "paused" or "processing" or "review_required" or "conflict"))return(ReplayState.NeedsReview,null);
        if(operation.HasConflict)return(ReplayState.Conflict,null);
        if(operation.RequiresReview)return(ReplayState.NeedsReview,null);
        if(operation.IsPaused)return(ReplayState.UserPaused,null);
        if(operation.AvailableAt is DateTimeOffset until && until>nowUtc)return(ReplayState.ProviderPaused,until);
        return !string.IsNullOrWhiteSpace(operation.LastError)?(ReplayState.NeedsReview,null):(ReplayState.Ready,null);
    }

    private static void IncludeRetry(ref DateTimeOffset? value, DateTimeOffset? next)
    { if (next is not null && (value is null || next < value)) value = next; }

    private static CleaningOperationProgress Count(ReadOnlySpan<int> counts, int total, DateTimeOffset? retry) => new(
        total, counts[(int)ReplayState.LocalOnly], counts[(int)ReplayState.ProviderResolved],
        counts[(int)ReplayState.Ready], counts[(int)ReplayState.UserPaused], counts[(int)ReplayState.ProviderPaused],
        counts[(int)ReplayState.NeedsReview], counts[(int)ReplayState.Conflict], counts[(int)ReplayState.Untracked],
        counts[(int)ReplayState.Skipped], counts[(int)ReplayState.Failed], counts[(int)ReplayState.Cancelled], retry)
        { Unconfirmed = counts[(int)ReplayState.Unconfirmed] };
}
