// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<MailSubscriptionRecordedBatchSnapshot> ReadOriginalMailingListCurrentActionRecordedSnapshotAsync(
        string cohortId,string batchId,CancellationToken token)
    {
        if(!MailCleaningCohortStorageFormat.IsCanonicalId(cohortId) || !MailCleaningCohortStorageFormat.IsCanonicalId(batchId))
            throw new ArgumentException("An original recorded child identity is required.");
        return RunFrozenCleaningReadAsync(async(connection,transaction,epoch,admission,cancellation)=>
        {
            // SAME original scalar/BLOB/hash/JSON/immutable graph reader and
            // cumulative admission precede typed child factories. No copy of
            // the child decoder, issuer, effect or queue-control owner.
            var child=await ReadSubscriptionActionBatchAsync(connection,transaction,cohortId,batchId,
                admission,cancellation).ConfigureAwait(false);
            var plan=child.Intent.CurrentActionsPlan ?? throw InvalidFrozenCleaningProjection();
            if(child.Phase is not (MailCleaningCohortBatchPhase.Held or MailCleaningCohortBatchPhase.Settling or MailCleaningCohortBatchPhase.Settled) ||
                !child.FilePublicationKnown || child.Receipt is not { } receipt || plan.SourceDatabaseEpoch!=epoch)
                throw InvalidFrozenCleaningProjection();
            OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(child.Intent,receipt);
            var current=receipt.CurrentActionsReceipt ?? throw InvalidFrozenCleaningProjection();
            var scope=plan.Scope;
            // Additional SQL parameters are charged before native bindings;
            // strings already belong to the admitted original decoded graph.
            if(!admission.Charge(workingBytes:checked(8192+4*(SubscriptionReplayTextWorking(scope.AccountId)+
                SubscriptionReplayTextWorking(scope.ExpectedAccountIncarnationId)+SubscriptionReplayTextWorking(scope.ExpectedLocalAccountGeneration)+
                SubscriptionReplayTextWorking(scope.SourceFolderId)+SubscriptionReplayTextWorking(plan.Link.CohortId)+
                SubscriptionReplayTextWorking(epoch)+SubscriptionReplayTextWorking(plan.Link.MembershipFingerprint)))))throw InvalidFrozenCleaningProjection();
            if(!await MatchesOriginalCleaningScopeAsync(connection,transaction,scope,cancellation).ConfigureAwait(false))
                throw InvalidFrozenCleaningProjection();
            var rootMatched=await ScalarAsync<long>(connection,"""
                SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohorts p
                    WHERE p.id=$parent AND p.owner_account_id=$account COLLATE BINARY AND p.source_account_id=$account COLLATE BINARY
                      AND p.row_action_format=2 AND p.requested_actions=$actions AND p.phase!='ImportedInert'
                      AND p.source_epoch=$epoch COLLATE BINARY AND p.membership_sha256=$membership COLLATE BINARY);
                """,cancellation,transaction,("$parent",plan.Link.CohortId),("$account",scope.AccountId),
                ("$actions",(int)plan.Link.Actions),("$epoch",epoch),("$membership",plan.Link.MembershipFingerprint)).ConfigureAwait(false)==1;
            if(!rootMatched)throw InvalidFrozenCleaningProjection();
            // 48-byte row + two48-byte leg values, reference destinations and
            // immutable copies fit this512-byte modeled output role per row.
            // Raw/SHA/summary working is separately charged by actual page.
            if(!admission.Charge(workingBytes:checked(8192+plan.Rows.Count*512L)))throw InvalidFrozenCleaningProjection();
            var rows=new List<MailSubscriptionRecordedRowObservation>(plan.Rows.Count);
            var at=0;var complete=true;
            for(var first=plan.Link.FirstOrdinal;first<plan.Link.FirstOrdinal+plan.Link.MemberCount;)
            {
                var count=checked((int)Math.Min(SubscriptionReplayRowsPerPage,plan.Link.FirstOrdinal+plan.Link.MemberCount-first));
                // The old128 leg-slot boundary is preserved in EACH64x2 page.
                // This original cumulative loan charges all pages, never a
                // prefix returned as the whole<=256 child or a GC refund.
                if(!admission.Charge(workingBytes:checked(count*2L*SubscriptionReplayLegWorking)))throw InvalidFrozenCleaningProjection();
                var members=await ReadFrozenCleaningMembersAsync(connection,transaction,cohortId,first,count,
                    admission,cancellation).ConfigureAwait(false);
                if(members.Count!=count)throw InvalidFrozenCleaningProjection();
                foreach(var member in members)
                {
                    if(at>=plan.Rows.Count || plan.Rows[at].Ordinal>member.Ordinal)continue;
                    var selected=plan.Rows[at];var result=current.Rows[at];
                    if(selected.Ordinal!=member.Ordinal || result.Ordinal!=selected.Ordinal || member.BatchId!=batchId ||
                        member.MessageId!=selected.MessageId || member.MessageLocalIncarnationToken!=selected.MessageLocalIncarnationToken ||
                        member.ReviewGeneration!=plan.Link.ReviewGeneration || member.ReviewFingerprint!=selected.ReviewFingerprint)
                        throw InvalidFrozenCleaningProjection();
                    var source=new MailSubscriptionReplayControlSource(plan.Link,selected.Ordinal,epoch,
                        result.Read?.OriginalWitness,result.Move?.OriginalReplayWitness);
                    // At most seven scalar/origin/writer/queue parameter
                    // groups for two legs; two original four-group prices
                    // cover eight. Missing witnesses add only actual plan
                    // writer operands, never a fabricated proof object.
                    if(!admission.Charge(workingBytes:checked(2*SubscriptionReplaySourceWorking(source)+
                        4*(SubscriptionReplayTextWorking(selected.MessageId)+SubscriptionReplayTextWorking(selected.MessageLocalIncarnationToken)+
                           SubscriptionReplayTextWorking(scope.AccountId)+SubscriptionReplayTextWorking(scope.SourceFolderId)+
                           SubscriptionReplayTextWorking(member.CommittedPlacementGeneration)+SubscriptionReplayTextWorking(selected.Read?.SourcePlacementGeneration)+
                           (selected.Read?.SelectedQueueWriterIdentity is { } readWriter?SubscriptionReplayWriterWorking(readWriter):0)+
                           (selected.Move?.SelectedQueueWriterIdentity is { } moveWriter?SubscriptionReplayWriterWorking(moveWriter):0)))))
                        throw InvalidFrozenCleaningProjection();
                    var sourceMatched=await MatchRecordedSubscriptionRowAsync(connection,transaction,plan,selected,member,
                        cancellation).ConfigureAwait(false);
                    var read=selected.Read is null?null:await ObserveRecordedSubscriptionReadAsync(connection,transaction,
                        source,selected,member,result.Read!,sourceMatched,cancellation).ConfigureAwait(false);
                    var move=selected.Move is null?null:await ObserveRecordedSubscriptionMoveAsync(connection,transaction,
                        source,selected,member,result.Move!,sourceMatched,cancellation).ConfigureAwait(false);
                    complete&=sourceMatched && (read is null || read.QueueObservation!=MailSubscriptionRecordedQueueObservation.Unavailable) &&
                        (move is null || move.QueueObservation!=MailSubscriptionRecordedQueueObservation.Unavailable);
                    rows.Add(new(selected.Ordinal,selected.MessageId,sourceMatched,read,move));at++;
                }
                first+=count;
            }
            if(at!=plan.Rows.Count || rows.Count!=plan.Rows.Count)throw InvalidFrozenCleaningProjection();
            return new MailSubscriptionRecordedBatchSnapshot(child,epoch,complete,Array.AsReadOnly(rows.ToArray()));
        },token,requireCleanObservation:true);
    }

    private async Task<bool> MatchRecordedSubscriptionRowAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailSubscriptionCurrentActionPlan plan,MailSubscriptionCurrentActionRowIntent selected,
        OriginalMailingListFrozenMember member,CancellationToken token)
    {
        // A known local Move uses its OWN committed placement. Otherwise this
        // is descriptive source-folder identity; where Read captured a source
        // placement it must still match. No current protection/effect grant is
        // inferred from this metadata, especially for an unconfirmed result.
        var moved=member.Outcome is MailCleaningMemberOutcome.LocalCommitted or MailCleaningMemberOutcome.ProviderQueued;
        if(moved && !MailCleaningCohortStorageFormat.IsCanonicalId(member.CommittedPlacementGeneration))return false;
        return await ScalarAsync<long>(connection,"""
            SELECT EXISTS(SELECT 1 FROM messages m JOIN message_row_incarnations i ON i.message_id=m.id
                LEFT JOIN message_folder_placements placement ON placement.message_id=m.id
                WHERE m.id=$message COLLATE BINARY AND m.account_id=$account COLLATE BINARY
                  AND i.incarnation=$incarnation COLLATE BINARY
                  AND (($moved=1 AND m.folder_id=$destination COLLATE BINARY AND placement.generation=$committed COLLATE BINARY)
                    OR ($moved=0 AND m.folder_id=$source COLLATE BINARY AND
                        ($before IS NULL OR placement.generation=$before COLLATE BINARY))));
            """,token,transaction,("$message",selected.MessageId),("$account",plan.Scope.AccountId),
            ("$incarnation",selected.MessageLocalIncarnationToken),("$moved",moved?1:0),
            ("$destination",plan.Link.DestinationFolderId),("$committed",member.CommittedPlacementGeneration),
            ("$source",plan.Scope.SourceFolderId),("$before",selected.Read?.SourcePlacementGeneration)).ConfigureAwait(false)==1;
    }

    private async Task<bool> MatchRecordedQueueWriterAsync(SqliteConnection connection,SqliteTransaction transaction,
        string operationId,string accountId,string messageId,string kind,QueueCreationIdentity? writer,CancellationToken token)
    {
        if(writer is null)return false;
        RequireQueueCreationIdentityShape(writer,accountId);
        return await ScalarAsync<long>(connection,$"""
            SELECT EXISTS(SELECT 1 FROM operation_queue WHERE id=$operation COLLATE BINARY AND account_id=$account COLLATE BINARY
                AND message_id=$message COLLATE BINARY AND kind=$kind COLLATE BINARY AND ({QueueCreationIdentityExactMatchSql}));
            """,token,transaction,("$operation",operationId),("$account",accountId),("$message",messageId),("$kind",kind),
            ("$creationIncarnationId",writer.AccountIncarnationId),("$creationProviderKind",writer.ProviderKind.ToString()),
            ("$creationPrimaryAddress",writer.PrimaryAddress),("$creationPrincipalIssuer",writer.PrincipalIssuer),
            ("$creationPrincipalSubject",writer.PrincipalSubject),("$creationPrincipalTenantId",writer.PrincipalTenantId),
            ("$creationImapWriterGeneration",writer.ImapWriterGeneration),("$creationImapAuthorityDigest",writer.ImapAuthorityDigest)).ConfigureAwait(false)==1;
    }

    private static async Task<bool> RecordedQueuePresentAsync(SqliteConnection connection,SqliteTransaction transaction,
        string operationId,CancellationToken token) => await ScalarAsync<long>(connection,
            "SELECT EXISTS(SELECT 1 FROM operation_queue WHERE id=$id COLLATE BINARY);",token,transaction,("$id",operationId)).ConfigureAwait(false)==1;

    private static async Task<bool> RecordedUnlinkedQueuePresentAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailSubscriptionReplayControlSource source,MailSubscriptionCurrentActionLeg leg,CancellationToken token) =>
        await ScalarAsync<long>(connection,"""
            SELECT EXISTS(SELECT 1 FROM operation_queue WHERE subscription_cohort_id=$parent AND subscription_batch_id=$batch
                AND subscription_member_ordinal=$ordinal AND subscription_action_leg=$leg);
            """,token,transaction,("$parent",source.Link.CohortId),("$batch",source.Link.BatchId),
            ("$ordinal",source.Ordinal),("$leg",leg.ToString())).ConfigureAwait(false)==1;

    private static MailSubscriptionRecordedLegObservation RecordedUnavailable(MailSubscriptionCurrentActionLeg leg,
        string? queue,bool negative) => new(leg,queue,MailSubscriptionRecordedQueueObservation.Unavailable,negative,null);

    private async Task<MailSubscriptionRecordedLegObservation> ObserveRecordedSubscriptionReadAsync(SqliteConnection connection,
        SqliteTransaction transaction,MailSubscriptionReplayControlSource source,MailSubscriptionCurrentActionRowIntent selected,
        OriginalMailingListFrozenMember member,MailSubscriptionReadActionReceipt receipt,bool sourceMatched,CancellationToken token)
    {
        var leg=MailSubscriptionCurrentActionLeg.Read;
        var cells=member.CurrentActionRead ?? throw InvalidFrozenCleaningProjection();
        var negative=receipt.CleanupHeld || cells.ReadCleanupHeld || receipt.ProviderCleanupHeld || receipt.LocalOutcome==MailSubscriptionReadLocalOutcome.Unconfirmed ||
            receipt.ProviderObservation is MailSubscriptionReadProviderObservation.Held or MailSubscriptionReadProviderObservation.Unconfirmed ||
            cells.ReadOperationId is not null && !cells.ReadPhysicalSettlementKnown;
        if(!sourceMatched || receipt.OperationId!=selected.Read!.OperationId ||
            cells.ReadOperationId is not null && cells.ReadOperationId!=receipt.OperationId || receipt.QueueOperationId!=cells.ReadQueueOperationId ||
            receipt.LocalOutcome!=cells.ReadLocalOutcome && !(receipt.LocalOutcome==MailSubscriptionReadLocalOutcome.Unconfirmed &&
                cells.ReadLocalOutcome is MailSubscriptionReadLocalOutcome.AlreadyRead or MailSubscriptionReadLocalOutcome.Committed) ||
            receipt.ActualBeforeIsRead!=cells.ReadBeforeIsRead || receipt.CleanupHeld!=cells.ReadCleanupHeld ||
            receipt.PhysicalSettlementKnown!=cells.ReadPhysicalSettlementKnown ||
            receipt.ProviderObservation!=cells.ReadProviderObservation || receipt.ProviderCleanupHeld!=cells.ReadProviderCleanupHeld ||
            receipt.ProviderTerminalKnown!=cells.ReadProviderTerminalKnown || receipt.ProviderRetirementKnown!=cells.ReadProviderRetirementKnown ||
            receipt.ProviderSourceLocation?.FolderProviderPath!=cells.ReadProviderFolderPath ||
            receipt.ProviderSourceLocation?.ProviderMessageId!=cells.ReadProviderMessageId ||
            receipt.ProviderSourceLocation?.UidValidity!=cells.ReadProviderUidValidity)
            return RecordedUnavailable(leg,receipt.QueueOperationId,negative);
        if(receipt.QueueOperationId is { } queue)
        {
            var matched=await MatchSubscriptionQueueOriginAsync(connection,transaction,source,leg,queue,selected.AccountId,token).ConfigureAwait(false);
            if(!matched)
                return negative && !await RecordedQueuePresentAsync(connection,transaction,queue,token).ConfigureAwait(false)
                    ?new(leg,queue,MailSubscriptionRecordedQueueObservation.KnownNegativeQueueUnknown,true,null):RecordedUnavailable(leg,queue,negative);
            if(!await MatchRecordedQueueWriterAsync(connection,transaction,queue,selected.AccountId,selected.MessageId,
                nameof(MessageOperationKind.MarkRead),selected.Read.SelectedQueueWriterIdentity,token).ConfigureAwait(false))
                return RecordedUnavailable(leg,queue,negative);
            if(receipt.OriginalWitness is { } witness)
            {
                if(witness.Writer!=selected.Read.SelectedQueueWriterIdentity)return RecordedUnavailable(leg,queue,negative);
                var observed=await ReadExactOriginalCleaningQueueRowAsync(connection,ReadControlProof(witness),transaction,token).ConfigureAwait(false);
                return observed is not null?new(leg,queue,MailSubscriptionRecordedQueueObservation.ExactQueued,negative,observed.Summary):
                    RecordedUnavailable(leg,queue,negative);
            }
            // Native member/receipt records an actual negative, but no exact
            // queue result was established. Never synthesize NotQueued/ACK.
            return negative?new(leg,queue,MailSubscriptionRecordedQueueObservation.KnownNegativeQueueUnknown,true,null):
                RecordedUnavailable(leg,queue,false);
        }
        if(negative)
            return await RecordedUnlinkedQueuePresentAsync(connection,transaction,source,leg,token).ConfigureAwait(false)
                ?RecordedUnavailable(leg,null,true):new(leg,null,MailSubscriptionRecordedQueueObservation.KnownNegativeQueueUnknown,true,null);
        var noQueue=await ObserveSubscriptionControlLegAsync(connection,transaction,source,leg,null,true,token).ConfigureAwait(false);
        return noQueue.ExactOriginalMatched && !noQueue.HasQueuedOperation
            ?new(leg,null,MailSubscriptionRecordedQueueObservation.KnownNotQueued,false,null):RecordedUnavailable(leg,null,false);
    }

    private async Task<MailSubscriptionRecordedLegObservation> ObserveRecordedSubscriptionMoveAsync(SqliteConnection connection,
        SqliteTransaction transaction,MailSubscriptionReplayControlSource source,MailSubscriptionCurrentActionRowIntent selected,
        OriginalMailingListFrozenMember member,CleaningOperationBatchItem receipt,bool sourceMatched,CancellationToken token)
    {
        var leg=MailSubscriptionCurrentActionLeg.Move;
        var negative=member.CleanupHeld || member.Outcome==MailCleaningMemberOutcome.EffectUnconfirmed ||
            receipt.State==CleaningOperationItemState.EffectUnconfirmed || member.OperationId is not null && !member.PhysicalSettlementKnown;
        if(!sourceMatched || member.OperationId is not null && member.OperationId!=selected.MoveOperationId ||
            receipt.QueueOperationId!=member.QueueOperationId || receipt.OperationKind!=selected.Move!.OperationKind)
            return RecordedUnavailable(leg,receipt.QueueOperationId,negative);
        if(receipt.QueueOperationId is { } queue)
        {
            var matched=await MatchSubscriptionQueueOriginAsync(connection,transaction,source,leg,queue,selected.AccountId,token).ConfigureAwait(false);
            if(!matched)
                return negative && !await RecordedQueuePresentAsync(connection,transaction,queue,token).ConfigureAwait(false)
                    ?new(leg,queue,MailSubscriptionRecordedQueueObservation.KnownNegativeQueueUnknown,true,null):RecordedUnavailable(leg,queue,negative);
            if(!await MatchRecordedQueueWriterAsync(connection,transaction,queue,selected.AccountId,selected.MessageId,
                selected.Move.OperationKind,selected.Move.SelectedQueueWriterIdentity,token).ConfigureAwait(false))
                return RecordedUnavailable(leg,queue,negative);
            if(receipt.OriginalReplayWitness is { } witness)
            {
                if(witness.Writer!=selected.Move.SelectedQueueWriterIdentity)return RecordedUnavailable(leg,queue,negative);
                var observed=await ReadExactOriginalCleaningQueueRowAsync(connection,MoveControlProof(witness),transaction,token).ConfigureAwait(false);
                return observed is not null?new(leg,queue,MailSubscriptionRecordedQueueObservation.ExactQueued,negative,observed.Summary):
                    RecordedUnavailable(leg,queue,negative);
            }
            return negative?new(leg,queue,MailSubscriptionRecordedQueueObservation.KnownNegativeQueueUnknown,true,null):
                RecordedUnavailable(leg,queue,false);
        }
        if(negative)
            return await RecordedUnlinkedQueuePresentAsync(connection,transaction,source,leg,token).ConfigureAwait(false)
                ?RecordedUnavailable(leg,null,true):new(leg,null,MailSubscriptionRecordedQueueObservation.KnownNegativeQueueUnknown,true,null);
        var noQueue=await ObserveSubscriptionControlLegAsync(connection,transaction,source,leg,null,true,token).ConfigureAwait(false);
        return noQueue.ExactOriginalMatched && !noQueue.HasQueuedOperation
            ?new(leg,null,MailSubscriptionRecordedQueueObservation.KnownNotQueued,false,null):RecordedUnavailable(leg,null,false);
    }
}
