// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<OriginalMailingListFrozenActionBatch> SettleOriginalMailingListCurrentActionEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication,long ordinal,CancellationToken token) =>
        RunRetainedSubscriptionActionCommandAsync(publication,operation=>
        {
            // No AllowsEffects predicate: actual outcome custody must survive a
            // prior identity/cleanup stop and may not reopen another entry.
            var actual=operation.ActualRowSettlements.SingleOrDefault(value=>value.Ordinal==ordinal)
                ?? throw InvalidFrozenCleaningProjection();
            var plan=operation.Plan;var row=plan.Rows.SingleOrDefault(value=>value.Ordinal==ordinal) ?? throw InvalidFrozenCleaningProjection();
            var effect=actual.Effect;
            if(effect.Ordinal!=ordinal || (effect.Read is not null)!=(row.Read is not null) ||
                (effect.Move is not null)!=(row.Move is not null) || row.Read is { } selectedRead &&
                    (effect.Read!.Source!=selectedRead.Request.Source || effect.Read.Kind!=MessageOperationKind.MarkRead) ||
                row.Move is not null && (effect.Move!.AccountId!=row.AccountId || effect.Move.MessageId!=row.MessageId ||
                    effect.Move.DestinationFolderId!=plan.Link.DestinationFolderId))throw InvalidFrozenCleaningProjection();
            return RunSubscriptionActionBatchCommandAsync(plan.Link.CohortId,plan.Link.BatchId,async(connection,transaction,epoch,admission,cancellation)=>
            {
                if(!admission.Charge(workingBytes:128L*1024*1024))throw InvalidFrozenCleaningProjection();
                var child=await RequireSubscriptionRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                var member=(await ReadFrozenCleaningMembersAsync(connection,transaction,plan.Link.CohortId,ordinal,1,admission,cancellation).ConfigureAwait(false))[0];
                var readCells=member.CurrentActionRead ?? throw InvalidFrozenCleaningProjection();
                if(member.BatchId!=plan.Link.BatchId || member.OperationId!=row.MoveOperationId || readCells.ReadOperationId!=row.Read?.OperationId)
                    throw InvalidFrozenCleaningProjection();
                var identityHeld=actual.EffectIdentityHeld;
                var issuerHeld=actual.IssuerCleanupHeld || effect.Failure is not null;
                var readKnown=effect.Read?.Disposition==MessageStateEffectDisposition.Committed && !identityHeld;
                var readNoEffect=effect.Read?.Disposition==MessageStateEffectDisposition.NoEffect && !identityHeld;
                var readHeld=identityHeld || issuerHeld || effect.Read?.CleanupHeld==true;
                var moveKnown=effect.Move?.Disposition==MessageMoveEffectDisposition.Committed && !identityHeld;
                var moveNoEffect=effect.Move?.Disposition==MessageMoveEffectDisposition.NoEffect && !identityHeld;
                var moveHeld=identityHeld || issuerHeld || effect.Move?.CleanupHeld==true;
                if(readKnown && (readCells.ReadLocalOutcome!=(effect.ReadAlreadySatisfied?MailSubscriptionReadLocalOutcome.AlreadyRead:MailSubscriptionReadLocalOutcome.Committed) ||
                    readCells.ReadBeforeIsRead!=effect.ActualBeforeIsRead || readCells.ReadQueueOperationId!=effect.Read!.CommittedQueueOperationId) ||
                    readNoEffect && readCells.ReadLocalOutcome!=MailSubscriptionReadLocalOutcome.Unconfirmed ||
                    moveKnown && (member.Outcome is not (MailCleaningMemberOutcome.LocalCommitted or MailCleaningMemberOutcome.ProviderQueued) ||
                        member.QueueOperationId!=effect.Move!.CommittedQueueOperationId || member.CommittedPlacementGeneration!=effect.Move.CommittedPlacementGeneration) ||
                    moveNoEffect && member.Outcome!=MailCleaningMemberOutcome.EffectUnconfirmed)throw InvalidFrozenCleaningProjection();
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE mail_cleaning_cohort_members SET
                        read_local_outcome=CASE WHEN $readNoEffect=1 THEN 'NoEffect' ELSE read_local_outcome END,
                        read_before_is_read=COALESCE(read_before_is_read,$before),
                        read_source_placement_generation=CASE WHEN $before IS NOT NULL THEN COALESCE(read_source_placement_generation,$placement) ELSE read_source_placement_generation END,
                        read_physical_settlement_known=CASE WHEN read_physical_settlement_known=1 THEN 1 ELSE $readSettled END,
                        read_cleanup_held=$readHeld,
                        outcome=CASE WHEN $moveNoEffect=1 THEN 'NoEffect' ELSE outcome END,
                        physical_settlement_known=CASE WHEN physical_settlement_known=1 THEN 1 ELSE $moveSettled END,
                        cleanup_held=$moveHeld
                    WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND read_operation_id IS $read AND operation_id IS $move;
                    ""","The original per-leg full Task settlement changed.",cancellation,
                    ("$readNoEffect",readNoEffect?1:0),("$before",effect.ActualBeforeIsRead is { } before?before?1:0:null),
                    ("$placement",row.Read?.SourcePlacementGeneration),("$readSettled",!readHeld && (readKnown||readNoEffect)?1:0),
                    ("$readHeld",row.Read is not null && readHeld?1:0),("$moveNoEffect",moveNoEffect?1:0),
                    ("$moveSettled",!moveHeld && (moveKnown||moveNoEffect)?1:0),("$moveHeld",row.Move is not null && moveHeld?1:0),
                    ("$parent",plan.Link.CohortId),("$ordinal",ordinal),("$batch",plan.Link.BatchId),
                    ("$read",row.Read?.OperationId),("$move",row.MoveOperationId)).ConfigureAwait(false);
                var prior=child.Receipt?.CurrentActionsReceipt;
                var rows=new MailSubscriptionCurrentActionRowReceipt[plan.Rows.Count];
                for(var at=0;at<rows.Length;at++)
                {
                    var selected=plan.Rows[at];
                    var old=prior?.Rows[at];
                    var read=old?.Read;
                    var move=old?.Move;
                    if(selected.Ordinal==ordinal)
                    {
                        if(selected.Read is not null)
                        {
                            if(readKnown && read is null)throw InvalidFrozenCleaningProjection();
                            read=(read ?? new(selected.Read.OperationId,MailSubscriptionReadLocalOutcome.Unconfirmed,null,null,null,false,false,
                                MailSubscriptionReadProviderObservation.NotQueued,null,false,false,false)) with
                            {
                                LocalOutcome=readNoEffect?MailSubscriptionReadLocalOutcome.NoEffect:read?.LocalOutcome??MailSubscriptionReadLocalOutcome.Unconfirmed,
                                ActualBeforeIsRead=read?.ActualBeforeIsRead??effect.ActualBeforeIsRead,
                                PhysicalSettlementKnown=read?.PhysicalSettlementKnown==true || !readHeld && (readKnown||readNoEffect),
                                CleanupHeld=readHeld
                            };
                        }
                        if(selected.Move is not null)
                        {
                            if(moveKnown && move is null)throw InvalidFrozenCleaningProjection();
                            if(moveNoEffect)move=new(selected.MessageId,selected.AccountId,selected.Move.OperationKind,
                                CleaningOperationItemState.Skipped,"The original row Task returned NoEffect.",null);
                            else move=move ?? new(selected.MessageId,selected.AccountId,selected.Move.OperationKind,
                                CleaningOperationItemState.EffectUnconfirmed,"The original row outcome is unconfirmed.",null);
                        }
                    }
                    else
                    {
                        if(selected.Read is not null && read is null)
                            read=new(selected.Read.OperationId,MailSubscriptionReadLocalOutcome.Unentered,null,null,null,false,false,
                                MailSubscriptionReadProviderObservation.NotQueued,null,false,false,false);
                        if(selected.Move is not null && move is null)
                            move=new(selected.MessageId,selected.AccountId,selected.Move.OperationKind,CleaningOperationItemState.Skipped,
                                "Not entered; no effect was requested for this coordinate.",null);
                    }
                    rows[at]=new(selected.Ordinal,selected.AccountId,selected.MessageId,read,move);
                }
                var image=SubscriptionReceiptImage(child,rows,child.Receipt?.CleanupHeld==true || readHeld || moveHeld);
                await WriteSubscriptionActionReceiptImageAsync(connection,transaction,child,image,cancellation).ConfigureAwait(false);
                await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,cancellation).ConfigureAwait(false);
                RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                    MailCleaningCohortStorageFormat.SelectedBudget);
                return await ReadSubscriptionActionBatchAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,admission,cancellation).ConfigureAwait(false);
            },token);
        });

    public Task<OriginalMailingListFrozenActionBatch> RetainOriginalMailingListCurrentActionReceiptAsync(
        IRetainedOriginalCleaningBatchPublication publication,CleaningOperationBatchRecord proposed,CancellationToken token) =>
        RunRetainedSubscriptionActionCommandAsync(publication,operation=>
        {
            var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
            if(!admission.Charge(workingBytes:256L*1024*1024))throw InvalidFrozenCleaningProjection();
            var candidate=OriginalCleaningBatchPolicy.SnapshotFinalCurrentActions(proposed);
            OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(operation.Intent,candidate);
            // Pending candidate is NOT operation.ActualReceipt. That property is
            // last known only; this write validates the actual private row Tasks.
            var plan=operation.Plan;
            return RunSubscriptionActionBatchCommandAsync(plan.Link.CohortId,plan.Link.BatchId,async(connection,transaction,epoch,loan,cancellation)=>
            {
                var child=await RequireSubscriptionRetainedChildAsync(connection,transaction,operation,loan,cancellation).ConfigureAwait(false);
                var members=await ReadFrozenCleaningMembersAsync(connection,transaction,plan.Link.CohortId,plan.Link.FirstOrdinal,
                    plan.Link.MemberCount,loan,cancellation).ConfigureAwait(false);
                var rows=new MailSubscriptionCurrentActionRowReceipt[plan.Rows.Count];
                var negative=candidate.CleanupHeld;
                for(var index=0;index<rows.Length;index++)
                {
                    var selected=plan.Rows[index];var value=candidate.CurrentActionsReceipt!.Rows[index];
                    var member=members[checked((int)(selected.Ordinal-plan.Link.FirstOrdinal))];
                    var cells=member.CurrentActionRead ?? throw InvalidFrozenCleaningProjection();
                    var prior=child.Receipt?.CurrentActionsReceipt?.Rows[index];
                    var actual=operation.ActualRowSettlements.SingleOrDefault(row=>row.Ordinal==selected.Ordinal);
                    if(member.BatchId!=plan.Link.BatchId || value.Ordinal!=selected.Ordinal || value.AccountId!=selected.AccountId ||
                        value.MessageId!=selected.MessageId || member.OperationId is not null && member.OperationId!=selected.MoveOperationId ||
                        cells.ReadOperationId is not null && cells.ReadOperationId!=selected.Read?.OperationId)throw InvalidFrozenCleaningProjection();
                    if(actual is null)
                    {
                        if(member.OperationId is not null || cells.ReadOperationId is not null ||
                            value.Read is not null && value.Read.LocalOutcome!=MailSubscriptionReadLocalOutcome.Unentered ||
                            value.Move is not null && value.Move.State is not (CleaningOperationItemState.Skipped or CleaningOperationItemState.Cancelled))
                            throw InvalidFrozenCleaningProjection();
                    }
                    else
                    {
                        if(actual.Effect.Ordinal!=selected.Ordinal || (actual.Effect.Read is not null)!=(selected.Read is not null) ||
                            (actual.Effect.Move is not null)!=(selected.Move is not null) ||
                            actual.EffectIdentityHeld || actual.IssuerCleanupHeld || actual.Effect.Failure is not null)
                        {
                            if(!candidate.CleanupHeld)throw InvalidFrozenCleaningProjection();negative=true;
                        }
                        if(selected.Read is { } read && (actual.Effect.Read is not { } observed || observed.Source!=read.Request.Source ||
                            observed.Kind!=MessageOperationKind.MarkRead || observed.CleanupHeld && !candidate.CleanupHeld ||
                            observed.Disposition==MessageStateEffectDisposition.NoEffect && cells.ReadLocalOutcome!=MailSubscriptionReadLocalOutcome.NoEffect ||
                            observed.Disposition==MessageStateEffectDisposition.Committed &&
                                cells.ReadLocalOutcome is not (MailSubscriptionReadLocalOutcome.AlreadyRead or MailSubscriptionReadLocalOutcome.Committed)))
                            throw InvalidFrozenCleaningProjection();
                        if(selected.Move is not null && (actual.Effect.Move is not { } moved || moved.AccountId!=selected.AccountId ||
                            moved.MessageId!=selected.MessageId || moved.DestinationFolderId!=plan.Link.DestinationFolderId ||
                            moved.CleanupHeld && !candidate.CleanupHeld || moved.Disposition==MessageMoveEffectDisposition.NoEffect && member.Outcome!=MailCleaningMemberOutcome.NoEffect ||
                            moved.Disposition==MessageMoveEffectDisposition.Committed && member.Outcome is not
                                (MailCleaningMemberOutcome.LocalCommitted or MailCleaningMemberOutcome.ProviderQueued)))throw InvalidFrozenCleaningProjection();
                    }
                    var readValue=value.Read;var moveValue=value.Move;
                    if(selected.Read is not null)
                    {
                        if(readValue is null || readValue.QueueOperationId!=cells.ReadQueueOperationId ||
                            readValue.OriginalWitness!=prior?.Read?.OriginalWitness ||
                            cells.ReadOperationId is not null && readValue.OperationId!=cells.ReadOperationId ||
                            readValue.LocalOutcome!=cells.ReadLocalOutcome && !(readValue.LocalOutcome==MailSubscriptionReadLocalOutcome.Unconfirmed &&
                                cells.ReadLocalOutcome is MailSubscriptionReadLocalOutcome.AlreadyRead or MailSubscriptionReadLocalOutcome.Committed) ||
                            readValue.ActualBeforeIsRead!=cells.ReadBeforeIsRead && readValue.LocalOutcome!=MailSubscriptionReadLocalOutcome.Unconfirmed)
                            throw InvalidFrozenCleaningProjection();
                        var positive=readValue.ProviderObservation is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead;
                        if(positive && (readValue.ProviderObservation!=cells.ReadProviderObservation ||
                            readValue.ProviderSourceLocation?.FolderProviderPath!=cells.ReadProviderFolderPath ||
                            readValue.ProviderSourceLocation?.ProviderMessageId!=cells.ReadProviderMessageId ||
                            readValue.ProviderSourceLocation?.UidValidity!=cells.ReadProviderUidValidity))throw InvalidFrozenCleaningProjection();
                        // Preserve newer actual stored provider progress rather
                        // than rewriting an older pending file-finalizer image.
                        readValue=readValue with {LocalOutcome=cells.ReadLocalOutcome,ActualBeforeIsRead=cells.ReadBeforeIsRead,
                            PhysicalSettlementKnown=cells.ReadPhysicalSettlementKnown,CleanupHeld=cells.ReadCleanupHeld,
                            ProviderObservation=cells.ReadProviderObservation,ProviderTerminalKnown=cells.ReadProviderTerminalKnown,
                            ProviderRetirementKnown=cells.ReadProviderRetirementKnown,ProviderCleanupHeld=cells.ReadProviderCleanupHeld,
                            ProviderSourceLocation=cells.ReadProviderFolderPath is null?null:new(cells.ReadProviderFolderPath,
                                cells.ReadProviderMessageId ?? throw InvalidFrozenCleaningProjection(),cells.ReadProviderUidValidity)};
                        negative|=cells.ReadCleanupHeld || cells.ReadProviderCleanupHeld || cells.ReadLocalOutcome==MailSubscriptionReadLocalOutcome.Unconfirmed ||
                            cells.ReadOperationId is not null && !cells.ReadPhysicalSettlementKnown;
                    }
                    if(selected.Move is not null)
                    {
                        if(moveValue is null || moveValue.QueueOperationId!=member.QueueOperationId ||
                            moveValue.OriginalReplayWitness!=prior?.Move?.OriginalReplayWitness)throw InvalidFrozenCleaningProjection();
                        var expected=member.Outcome switch
                        {
                            MailCleaningMemberOutcome.LocalCommitted=>CleaningOperationItemState.CompletedLocalOnly,
                            MailCleaningMemberOutcome.ProviderQueued=>CleaningOperationItemState.QueuedForProviderReplay,
                            MailCleaningMemberOutcome.EffectUnconfirmed=>CleaningOperationItemState.EffectUnconfirmed,
                            _=>CleaningOperationItemState.Skipped
                        };
                        if(moveValue.State!=expected && !(actual is null && moveValue.State==CleaningOperationItemState.Cancelled) &&
                            !(moveValue.State==CleaningOperationItemState.EffectUnconfirmed && expected is
                                CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay))throw InvalidFrozenCleaningProjection();
                        if(expected is CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay && prior?.Move is { } known)
                            moveValue=known;
                        negative|=member.CleanupHeld || member.Outcome==MailCleaningMemberOutcome.EffectUnconfirmed ||
                            member.OperationId is not null && !member.PhysicalSettlementKnown;
                    }
                    rows[index]=new(selected.Ordinal,selected.AccountId,selected.MessageId,readValue,moveValue);
                }
                var image=SubscriptionReceiptImage(child,rows,negative) with
                {State=negative?CleaningOperationBatchState.Partial:candidate.State,CompletedAtUtc=candidate.CompletedAtUtc};
                await WriteSubscriptionActionReceiptImageAsync(connection,transaction,child,image,cancellation).ConfigureAwait(false);
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE mail_cleaning_cohort_batches SET phase=$phase,revision=revision+1
                    WHERE cohort_id=$parent AND id=$batch AND row_action_format=2 AND phase IN('PublicationKnown','Entered','Held','Settling','Settled');
                    ""","The exact original subscription result phase changed.",cancellation,("$phase",negative?"Held":"Settling"),
                    ("$parent",plan.Link.CohortId),("$batch",plan.Link.BatchId)).ConfigureAwait(false);
                await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,cancellation).ConfigureAwait(false);
                RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,loan,cancellation).ConfigureAwait(false),
                    MailCleaningCohortStorageFormat.SelectedBudget);
                return await ReadSubscriptionActionBatchAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,loan,cancellation).ConfigureAwait(false);
            },token,admission);
        });

    public Task<OriginalMailingListFrozenActionBatch> AcknowledgeOriginalMailingListCurrentActionRetirementAsync(
        IRetainedOriginalCleaningBatchPublication publication,CancellationToken token) =>
        RunRetainedSubscriptionActionCommandAsync(publication,operation=>
        {
            if(operation.AllowsEffects || !operation.FileRetirementKnown || !operation.PhysicalSettlementKnown ||
                operation.HasUnsettledBookkeeping || operation.ActualReceipt is not {CleanupHeld:false,UnconfirmedCount:0})
                throw InvalidFrozenCleaningProjection();
            var plan=operation.Plan;
            return RunSubscriptionActionBatchCommandAsync(plan.Link.CohortId,plan.Link.BatchId,async(connection,transaction,epoch,admission,cancellation)=>
            {
                var child=await RequireSubscriptionRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                if(child.Phase is not (MailCleaningCohortBatchPhase.Settling or MailCleaningCohortBatchPhase.Settled) || child.Receipt is null)
                    throw InvalidFrozenCleaningProjection();
                // The file may truthfully contain an older pending provider
                // snapshot. It must be a monotonic prefix of current Data, not
                // an invented equality/ACK or a replacement of newer facts.
                OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(child.Intent,operation.ActualReceipt);
                OriginalCleaningBatchPolicy.RequireMonotonicCurrentActionsReceipt(operation.ActualReceipt,child.Receipt);
                var debt=await ScalarAsync<long>(connection,"""
                    SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND batch_id=$batch AND
                        (cleanup_held!=0 OR outcome='EffectUnconfirmed' OR read_cleanup_held!=0 OR read_provider_cleanup_held!=0 OR
                         read_local_outcome='Unconfirmed' OR
                         (operation_id IS NOT NULL AND physical_settlement_known!=1) OR
                         (read_operation_id IS NOT NULL AND read_physical_settlement_known!=1));
                    """,cancellation,transaction,("$parent",plan.Link.CohortId),("$batch",plan.Link.BatchId)).ConfigureAwait(false);
                if(debt!=0)throw new InvalidOperationException("The actual original per-leg settlement remains held.");
                if(child.Phase!=MailCleaningCohortBatchPhase.Settled)
                    await WriteLocalProfileRowAsync(connection,transaction,"""
                        UPDATE mail_cleaning_cohort_batches SET phase='Settled',file_retirement_known=1,physical_settlement_known=1,revision=revision+1
                        WHERE cohort_id=$parent AND id=$batch AND row_action_format=2 AND phase='Settling';
                        ""","The exact original subscription file retirement changed.",cancellation,("$parent",plan.Link.CohortId),("$batch",plan.Link.BatchId)).ConfigureAwait(false);
                await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,cancellation).ConfigureAwait(false);
                RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                    MailCleaningCohortStorageFormat.SelectedBudget);
                return await ReadSubscriptionActionBatchAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,admission,cancellation).ConfigureAwait(false);
            },token);
        });

    public Task<MailCleaningCohortResult> ResumeOriginalMailingListCurrentActionsAsync(string cohortId,long expectedRevision,CancellationToken token) =>
        ResumeOriginalMailingListFrozenCohortAsync(cohortId,expectedRevision,token);

    public Task<MailCleaningCohortResult> CompleteOriginalMailingListCurrentActionsAsync(string cohortId,long expectedRevision,CancellationToken token) =>
        CompleteOriginalMailingListFrozenCohortAsync(cohortId,expectedRevision,token);

    private static CleaningOperationBatchRecord SubscriptionReceiptImage(OriginalMailingListFrozenActionBatch child,
        MailSubscriptionCurrentActionRowReceipt[] rows,bool cleanupHeld)
    {
        var actions=child.Link.Actions;
        var completed=rows.Count(row=>OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(actions,row.Read?.LocalOutcome,row.Move?.State).Completed);
        var uncertain=rows.Count(row=>OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(actions,row.Read?.LocalOutcome,row.Move?.State).Unconfirmed);
        var failed=rows.Count(row=>OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(actions,row.Read?.LocalOutcome,row.Move?.State).Failed);
        return new(child.Intent.Id,child.Intent.AdmittedAtUtc,DateTimeOffset.UtcNow,child.Intent.GroupId,child.Intent.GroupTitle,
            child.Intent.ActionKey,child.Intent.ActionLabel,CleaningOperationBatchState.Partial,rows.Length,completed,
            rows.Length-completed-uncertain-failed,failed,Array.Empty<CleaningOperationBatchItem>())
        {SourceAccountIds=child.Intent.ApprovedAccountIds,CurrentActionsReceipt=new(child.Link,Array.AsReadOnly(rows)),
            UnconfirmedCount=uncertain,CleanupHeld=cleanupHeld};
    }
}
