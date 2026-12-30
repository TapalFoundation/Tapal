// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // The original local state UPDATE, factored once without acquiring another
    // lifecycle/connection/transaction. Existing local state and the explicit
    // subscription Read leg use this SAME primitive. The exact row guard is
    // unchanged; the enclosing original transaction owns counts and commit.
    private async Task ApplyOriginalLocalStateProjectionAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, string messageId, string localIncarnationToken,
        bool? isRead, bool? isFlagged, CancellationToken cancellationToken)
    {
        var assignments = new List<string>();
        var parameters = new List<(string Name, object? Value)>
        {
            ("$messageId", messageId),
            ("$accountId", accountId),
            ("$incarnation", localIncarnationToken)
        };

        if (isRead is not null)
        {
            assignments.Add("is_read = $isRead");
            parameters.Add(("$isRead", isRead.Value ? 1 : 0));
        }

        if (isFlagged is not null)
        {
            assignments.Add("is_flagged = $isFlagged");
            parameters.Add(("$isFlagged", isFlagged.Value ? 1 : 0));
        }

        await ExecuteNonQueryAsync(
            connection,
            $"UPDATE messages SET {string.Join(", ", assignments)} WHERE id = $messageId AND account_id = $accountId " +
                "AND EXISTS(SELECT 1 FROM message_row_incarnations v " +
                "WHERE v.message_id = $messageId AND v.incarnation COLLATE BINARY = $incarnation);",
            cancellationToken,
            transaction,
            parameters: parameters.ToArray());

        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
            throw new InvalidOperationException("The selected message row changed before its state could be updated.");
    }

    // Current-action queue insertion is opt-in at the original insert factory.
    // Old callers supply null and every old independent column stays NULL.
    private const string SubscriptionActionQueueColumnsSql =
        "subscription_action_format,subscription_cohort_id,subscription_batch_id," +
        "subscription_member_ordinal,subscription_requested_actions,subscription_action_leg," +
        "subscription_read_operation_id,subscription_move_operation_id,subscription_required_read_operation_id";
    private const string SubscriptionActionQueueValuesSql =
        "$subscriptionFormat,$subscriptionParent,$subscriptionBatch,$subscriptionOrdinal," +
        "$subscriptionActions,$subscriptionLeg,$subscriptionRead,$subscriptionMove,$subscriptionRequiredRead";

    private static void AddSubscriptionActionQueueParameters(SqliteCommand command,
        QueuedMailOperation operation, MailSubscriptionCurrentActionQueueOrigin? origin)
    {
        if (operation.SubscriptionCurrentActions != origin ||
            origin is not null && (!MailSubscriptionCurrentActionsFormat.IsQueueOrigin(origin,operation.Id,operation.Kind) ||
                operation.RulesOriginFormat != 0 ||
                origin.Leg == MailSubscriptionCurrentActionLeg.Read &&
                    (operation.Kind != MessageOperationKind.MarkRead || operation.Id != origin.ReadOperationId) ||
                origin.Leg == MailSubscriptionCurrentActionLeg.Move &&
                    (operation.Kind is not (MessageOperationKind.Move or MessageOperationKind.Archive or MessageOperationKind.Delete) ||
                     operation.Id != origin.MoveOperationId)))
            throw new InvalidOperationException("The original subscription queue origin is unavailable.");
        AddParameter(command, "$subscriptionFormat", origin?.RowActionFormat);
        AddParameter(command, "$subscriptionParent", origin?.CohortId);
        AddParameter(command, "$subscriptionBatch", origin?.BatchId);
        AddParameter(command, "$subscriptionOrdinal", origin?.MemberOrdinal);
        AddParameter(command, "$subscriptionActions", origin is null ? null : (int)origin.Actions);
        AddParameter(command, "$subscriptionLeg", origin?.Leg.ToString());
        AddParameter(command, "$subscriptionRead", origin?.ReadOperationId);
        AddParameter(command, "$subscriptionMove", origin?.MoveOperationId);
        AddParameter(command, "$subscriptionRequiredRead", origin?.RequiredReadOperationId);
    }
    private sealed class SubscriptionActionTransaction
    {
        internal readonly IRetainedOriginalSubscriptionCurrentActionOperation Operation;
        internal readonly MailSubscriptionCurrentActionEffectRequest Request;
        internal readonly MailSubscriptionCurrentActionRowIntent Row;
        internal readonly OriginalCleaningOutputAdmission Output;
        internal bool Prepared, CommitReturned, BeforeIsRead;
        internal MessageStateEffectResult? PreparedReadResult;
        internal QueuedMailOperation? EffectiveReadOperation;
        internal SubscriptionActionTransaction(IRetainedOriginalSubscriptionCurrentActionOperation operation,
            MailSubscriptionCurrentActionEffectRequest request, MailSubscriptionCurrentActionRowIntent row,
            OriginalCleaningOutputAdmission output)
        { Operation=operation; Request=request; Row=row; Output=output; EffectiveReadOperation=request.ReadOperation; }
        // Set before any allocating outward result or original physical cleanup.
        internal void ObserveCommitReturned() => CommitReturned=true;
    }

    private IRetainedOriginalSubscriptionCurrentActionOperation RetainSubscriptionActionPublication(
        IRetainedOriginalCleaningBatchPublication publication) =>
        (originalCleaningBatchIssuer ?? throw new InvalidOperationException("The original Cleaning publisher is unavailable."))
            .RetainOriginalSubscriptionCurrentActionBatch(publication,this);

    public Task<MailSubscriptionCurrentActionEffectResult> ApplyOriginalSubscriptionCurrentActionsAsync(
        MailSubscriptionCurrentActionEffectRequest request, IQueueCreationIdentityAdmission? admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var output=new OriginalCleaningOutputAdmission();
        if(!output.Charge(65536,32768))throw InvalidFrozenCleaningProjection();
        // The actual entire original write and all its retirements run on this
        // one retained worker Task. No per-leg public helper chaining.
        return Task.Run(async () =>
        {
            var operation=RetainSubscriptionActionPublication(request.Publication);
            MailSubscriptionCurrentActionEffectResult? result=null;Exception? first=null;Exception? retirement=null;
            try
            {
                result=await RunBodyAsync().ConfigureAwait(false);
                first=result.Failure; // Actual typed body failure precedes loan retirement too.
            }
            catch(Exception error){first=error;}
            try{operation.Dispose();}catch(Exception cleanup){retirement=cleanup;}
            if(retirement is not null)
                first=first is null?retirement:new AggregateException(
                    "The original subscription result and later publisher retirement need review.",first,retirement);
            if(result is null || first is OutOfMemoryException || retirement is OutOfMemoryException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first ?? InvalidFrozenCleaningProjection()).Throw();
                throw InvalidFrozenCleaningProjection();
            }
            // Preserve the actual known per-leg result through publisher-loan
            // cleanup. The original mutation domain keeps its own FIRST too.
            return first is null?result:result with
            {
                Read=result.Read is null?null:result.Read with {CleanupHeld=true,Failure=first,ReviewDetail=first.GetType().Name},
                Move=result.Move is null?null:result.Move with {CleanupHeld=true,ReviewDetail=first.GetType().Name},
                Failure=first
            };
            async Task<MailSubscriptionCurrentActionEffectResult> RunBodyAsync()
            {
            var plan=operation.Plan;
            if(!operation.AllowsEffects || !operation.FilePublicationKnown || !MailSubscriptionCurrentActionsFormat.IsPlan(plan))
                throw InvalidFrozenCleaningProjection();
            var row=plan.Rows.SingleOrDefault(value=>value.Ordinal==request.Ordinal)
                ?? throw InvalidFrozenCleaningProjection();
            if(request.CurrentOriginal.Scope!=plan.Scope || request.CurrentOriginal.DatabaseEpoch!=plan.SourceDatabaseEpoch ||
                request.CurrentOriginal.Row.Source.AccountId!=row.AccountId || request.CurrentOriginal.Row.Source.MessageId!=row.MessageId ||
                request.CurrentOriginal.Row.Source.MessageLocalIncarnationToken!=row.MessageLocalIncarnationToken)
                throw InvalidFrozenCleaningProjection();
            var replay=MailSubscriptionCurrentActionsFormat.RequiresReplay(plan.Scope.ExpectedProviderKind);
            if(replay!=(admission is not null) ||
                (request.ReadOperation is not null)!=(replay && row.Read is not null) ||
                (request.MoveOperation is not null)!=(replay && row.Move is not null))throw InvalidFrozenCleaningProjection();
            var context=new SubscriptionActionTransaction(operation,request,row,output);
            foreach(var queued in new[] { request.ReadOperation, request.MoveOperation })
                if(queued is not null && (queued.SerializedPayload is not {Length:>0 and <=65536} payload ||
                    System.Text.Encoding.UTF8.GetByteCount(payload)>65536 ||
                    !output.Charge(checked(8L*payload.Length+16384),checked(4L*payload.Length+8192))))
                    throw InvalidFrozenCleaningProjection();
            if(request.ReadOperation is { } read)
                RequireSubscriptionReadOperation(context,read,admission!,cancellationToken);
            if(request.MoveOperation is { } move &&
                (move.Id!=row.MoveOperationId || move.AccountId!=row.AccountId || move.MessageId!=row.MessageId ||
                 move.Kind.ToString()!=row.Move!.OperationKind || move.CreationIdentity!=row.Move.SelectedQueueWriterIdentity ||
                 move.CreationIdentity!=admission!.Identity || move.SubscriptionCurrentActions!=SubscriptionOrigin(context,MailSubscriptionCurrentActionLeg.Move)))
                throw InvalidFrozenCleaningProjection();
            MessageMoveEffectResult? moved=null;
            MessageStateEffectResult? readResult=null;
            if(row.Move is { } selectedMove)
            {
                var route=selectedMove.ExpectedMoveRoute ?? throw InvalidFrozenCleaningProjection();
                if(request.MoveOperation is { } queuedMove)
                    moved=await ApplyMessageMoveOperationWithEffectCoreAsync(queuedMove,plan.Link.DestinationFolderId!,
                        row.MessageLocalIncarnationToken,route,null,null,plan.Scope.ExpectedProviderKind,
                        plan.Scope.ExpectedLocalAccountGeneration,admission!,cancellationToken,
                        request.CurrentOriginal,output,subscription:context).ConfigureAwait(false);
                else
                    moved=await MoveMessageToFolderWithEffectCoreAsync(row.AccountId,null,row.MessageId,plan.Link.DestinationFolderId!,
                        row.MessageLocalIncarnationToken,route,null,plan.Scope.ExpectedProviderKind,
                        plan.Scope.ExpectedLocalAccountGeneration,cancellationToken,
                        request.CurrentOriginal,output,subscription:context).ConfigureAwait(false);
                if(row.Read is not null)
                    readResult=context.CommitReturned ? context.PreparedReadResult! with {CleanupHeld=moved.CleanupHeld} :
                        new(moved.Disposition==MessageMoveEffectDisposition.NoEffect?MessageStateEffectDisposition.NoEffect:MessageStateEffectDisposition.Unconfirmed,
                            row.Read.Request.Source,MessageOperationKind.MarkRead,null,request.ReadOperation?.Id,moved.CleanupHeld,moved.ReviewDetail);
            }
            else
            {
                var selectedRead=row.Read ?? throw InvalidFrozenCleaningProjection();
                MessageStateEffectResult Result(MessageStateEffectDisposition disposition) => new(disposition,selectedRead.Request.Source,
                    MessageOperationKind.MarkRead,disposition==MessageStateEffectDisposition.Committed?request.ReadOperation?.Id:null,
                    disposition==MessageStateEffectDisposition.Unconfirmed?request.ReadOperation?.Id:null,false,null);
                try
                {
                    var committed=request.ReadOperation is { } queuedRead
                        ? await ApplyMessageStateOperationCoreAsync(queuedRead,admission!,null,null,cancellationToken,
                            selectedRead.Request,subscription:context).ConfigureAwait(false)
                        : await UpdateMessageStateCoreAsync(row.AccountId,row.MessageId,row.MessageLocalIncarnationToken,true,null,
                            null,null,cancellationToken,selectedRead.Request,subscription:context).ConfigureAwait(false);
                    readResult=context.CommitReturned?context.PreparedReadResult:Result(committed?MessageStateEffectDisposition.Unconfirmed:MessageStateEffectDisposition.NoEffect);
                }
                catch(Exception error) when(error is not OutOfMemoryException)
                {
                    readResult=(context.CommitReturned?context.PreparedReadResult!:Result(MessageStateEffectDisposition.Unconfirmed)) with
                        {CleanupHeld=true,ReviewDetail=error.GetType().Name,Failure=error};
                }
            }
            return new(request.Ordinal,readResult,context.CommitReturned && context.BeforeIsRead && row.Read is not null,
                context.Prepared && row.Read is not null?context.BeforeIsRead:null,moved) {Failure=readResult?.Failure};
            }
        },cancellationToken);
    }

    private static MailSubscriptionCurrentActionQueueOrigin SubscriptionOrigin(SubscriptionActionTransaction context,
        MailSubscriptionCurrentActionLeg leg)
    {
        var link=context.Operation.Plan.Link;var row=context.Row;
        return new(MailSubscriptionCurrentActionsFormat.RowActionFormat,link.CohortId,link.BatchId,row.Ordinal,link.Actions,leg,
            row.Read?.OperationId,row.MoveOperationId,leg==MailSubscriptionCurrentActionLeg.Move && row.Read is not null?row.Read.OperationId:null);
    }

    private static void RequireSubscriptionReadOperation(SubscriptionActionTransaction context,
        QueuedMailOperation operation,IQueueCreationIdentityAdmission admission,CancellationToken token)
    {
        ValidateFreshMessageOperation(operation,token);
        var row=context.Row;var read=row.Read ?? throw InvalidFrozenCleaningProjection();
        if(operation.Id!=read.OperationId || operation.Kind!=MessageOperationKind.MarkRead || operation.AccountId!=row.AccountId ||
            operation.MessageId!=row.MessageId || operation.CreationIdentity!=read.SelectedQueueWriterIdentity ||
            operation.CreationIdentity!=admission.Identity || operation.SubscriptionCurrentActions!=SubscriptionOrigin(context,MailSubscriptionCurrentActionLeg.Read))
            throw InvalidFrozenCleaningProjection();
        var payload=ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(operation);
        if(!payload.IsRead || payload.Message!=read.Request.SourceLocation)throw InvalidFrozenCleaningProjection();
    }

    private async Task<bool> PrepareSubscriptionActionAsync(SqliteConnection connection,SqliteTransaction transaction,
        SubscriptionActionTransaction context,MailMessageSummary? admittedMoveSummary,CancellationToken token)
    {
        if(context.Prepared)throw InvalidFrozenCleaningProjection();
        var plan=context.Operation.Plan;var row=context.Row;
        var summary=admittedMoveSummary ?? await MatchOriginalCleaningSourceAsync(connection,transaction,
            context.Request.CurrentOriginal,context.Output,row.AccountId,row.MessageId,row.MessageLocalIncarnationToken,
            plan.Scope.ExpectedProviderKind,plan.Scope.ExpectedLocalAccountGeneration,null,token).ConfigureAwait(false);
        if(summary is null || row.Read is { } read && (summary.IsRead!=read.Request.ExpectedCurrentValue ||
            summary.FolderId!=read.Request.SourceFolderId || (summary.ProviderMessageId??summary.Id)!=read.Request.SourceLocation.ProviderMessageId ||
            !await MatchesOriginalMessageStateRouteAsync(connection,transaction,read.Request,token).ConfigureAwait(false)))return false;
        if(row.Read is { } capturedRead && (context.Request.CurrentOriginal.Row.ReadSource is not { } readSource ||
            readSource.SourcePlacementGeneration!=capturedRead.SourcePlacementGeneration || readSource.RequestedSourceLocation!=capturedRead.Request.SourceLocation))return false;
        var fingerprint=MailSubscriptionCurrentActionsFormat.CreateReviewFingerprint(plan.Link.Actions,plan.Scope,plan.SourceDatabaseEpoch,row.Ordinal,
            context.Request.CurrentOriginal.Row,context.Request.CurrentOriginal.ProtectionHeaders,plan.Link.UsesPublishedHeaders);
        if(fingerprint!=row.ReviewFingerprint || !context.Operation.AllowsEffects || !context.Operation.FilePublicationKnown)
            return false;
        // All native operands are bounded by the SAME actual plan before this
        // scalar-only join. No full stored JSON/string factory precedes funding.
        var matched=await ScalarAsync<long>(connection,"""
            SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohorts p
              JOIN mail_cleaning_cohort_batches b ON b.cohort_id=p.id
              JOIN mail_cleaning_cohort_members m ON m.cohort_id=p.id
              WHERE p.id=$parent AND p.row_action_format=2 AND p.requested_actions=$actions AND p.phase='Approved'
                AND p.revision=$revision AND p.review_generation=$generation AND p.membership_sha256=$membership AND p.review_sha256=$root
                AND p.source_epoch=$epoch AND p.source_account_id=$account
                AND b.id=$batch AND b.row_action_format=2 AND b.phase='Entered' AND b.file_publication_known=1
                AND b.intent_sha256=$intent AND b.parent_revision=$revision AND b.review_generation=$generation
                AND b.membership_sha256=$membership AND b.review_sha256=$root
                AND m.ordinal=$ordinal AND m.batch_id=b.id AND m.message_id=$message AND m.message_incarnation=$incarnation
                AND m.review_generation=$generation AND m.review_state='Eligible' AND m.review_sha256=$review
                AND m.read_operation_id IS $read AND m.operation_id IS $move
                AND m.read_cleanup_held=0 AND m.cleanup_held=0
                AND (($read IS NULL AND m.read_local_outcome='NotRequested') OR ($read IS NOT NULL AND m.read_local_outcome='Unconfirmed'))
                AND (($move IS NULL AND m.outcome='Excluded') OR ($move IS NOT NULL AND m.outcome='EffectUnconfirmed'))
                AND EXISTS(SELECT 1 FROM message_folder_placements placement WHERE placement.message_id=$message
                    AND ($placement IS NULL OR placement.generation=$placement)));
            """,token,transaction,("$parent",plan.Link.CohortId),("$actions",(int)plan.Link.Actions),
            ("$revision",plan.Link.ParentRevision),("$generation",plan.Link.ReviewGeneration),("$membership",plan.Link.MembershipFingerprint),
            ("$root",plan.Link.ReviewFingerprint),("$epoch",plan.SourceDatabaseEpoch),("$account",row.AccountId),
            ("$batch",plan.Link.BatchId),("$intent",context.Operation.IntentFingerprint),("$ordinal",row.Ordinal),
            ("$message",row.MessageId),("$incarnation",row.MessageLocalIncarnationToken),("$review",row.ReviewFingerprint),
            ("$read",row.Read?.OperationId),("$move",row.MoveOperationId),("$placement",row.Read?.SourcePlacementGeneration)).ConfigureAwait(false);
        if(matched!=1)return false;
        if(row.Read is { } imapRead && context.EffectiveReadOperation is { } imapOperation &&
            plan.Scope.ExpectedProviderKind==MailProviderKind.ImapSmtp)
        {
            RemoteMessageLocation confirmed;
            try{confirmed=await ReadConfirmedOriginalUndoImapRouteAsync(connection,transaction,row.AccountId,row.MessageId,
                imapRead.Request.SourceLocation.FolderProviderPath,imapRead.Request.SourceLocation.ProviderMessageId,token).ConfigureAwait(false);}
            catch(OriginalUndoAdmissionHeldException){return false;}
            if(!MailSubscriptionCurrentActionsFormat.SameRequestedReadLocation(imapRead.Request.SourceLocation,confirmed,MailProviderKind.ImapSmtp) ||
                !context.Output.Charge(1024*1024,512*1024))return false;
            // Actual same-snapshot source epoch, not an IsRead/route rebase from
            // a DTO. IDs, selected writer and typed origin remain unchanged.
            var payload=ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.MarkRead,new MarkReadMailOperation(confirmed,true));
            if(payload.Length>65536 || System.Text.Encoding.UTF8.GetByteCount(payload)>65536)return false;
            context.EffectiveReadOperation=imapOperation with {SerializedPayload=payload};
        }
        context.BeforeIsRead=summary.IsRead;
        if(row.Read is { } selected)
            context.PreparedReadResult=new(MessageStateEffectDisposition.Committed,selected.Request.Source,MessageOperationKind.MarkRead,
                context.Request.ReadOperation?.Id,null,false,null);
        context.Prepared=true;
        return true;
    }

    private async Task ApplySubscriptionReadProjectionAsync(SqliteConnection connection,SqliteTransaction transaction,
        SubscriptionActionTransaction context,CancellationToken token)
    {
        if(!context.Prepared)throw InvalidFrozenCleaningProjection();
        if(context.Row.Read is null)return;
        if(context.EffectiveReadOperation is { } queued)
            await InsertFreshMessageOperationAsync(connection,transaction,queued,token,SubscriptionOrigin(context,MailSubscriptionCurrentActionLeg.Read)).ConfigureAwait(false);
        // Already local read still issues a real queued ensure-read when the
        // selected account replays remotely. It is not a provider observation.
        if(!context.BeforeIsRead)
            await ApplyOriginalLocalStateProjectionAsync(connection,transaction,context.Row.AccountId,context.Row.MessageId,
                context.Row.MessageLocalIncarnationToken,true,null,token).ConfigureAwait(false);
    }

}
