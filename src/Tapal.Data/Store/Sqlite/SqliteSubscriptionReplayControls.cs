// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Threading;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // The existing128 exact-summary leg slots admit64 two-leg message sources.
    // Queue payload remains the original64KiB. These modeled working debits
    // precede SHA/parser/summary factories; they are not native/CLR heap proof.
    private const int SubscriptionReplayRowsPerPage=128/2;
    private const long SubscriptionReplayLegWorking=8L*65536+32768;

    private sealed class SubscriptionReplayCommitUncertainException(Exception cause)
        : IOException("The original sync-control Commit is unconfirmed.",cause) { }
    private sealed class SubscriptionReplayAcknowledgedCleanupException(
        MailSubscriptionReplayRowTransitionResult known,IReadOnlyList<Exception> failures)
        : IOException("The original sync-control result is known; cleanup needs review.",failures.FirstOrDefault())
    { internal MailSubscriptionReplayRowTransitionResult Known {get;}=known; }

    private static bool ValidSubscriptionReplayControlSource(MailSubscriptionReplayControlSource? source) =>
        source is not null && MailSubscriptionCurrentActionsFormat.IsLink(source.Link) &&
        MailCleaningCohortStorageFormat.IsCanonicalId(source.SourceDatabaseEpoch) &&
        source.Ordinal>=source.Link.FirstOrdinal && source.Ordinal-source.Link.FirstOrdinal<source.Link.MemberCount &&
        (source.ReadWitness is null || MailSubscriptionCurrentActionsFormat.HasRead(source.Link.Actions) &&
            MailSubscriptionCurrentActionsFormat.IsReadWitness(source.ReadWitness)) &&
        (source.MoveWitness is null || MailSubscriptionCurrentActionsFormat.HasMove(source.Link.Actions) &&
            IsBoundedCleaningReplayPageWitness(source.MoveWitness)) &&
        (source.ReadWitness is null || source.MoveWitness is null ||
            source.ReadWitness.Source.AccountId==source.MoveWitness.AccountId &&
            source.ReadWitness.Source.MessageId==source.MoveWitness.MessageId &&
            source.ReadWitness.Writer==source.MoveWitness.Writer);

    private static long SubscriptionReplayTextWorking(string? value) => value is null?0:
        checked(8L*value.Length+4L*StrictReplayPayloadEncoding.GetByteCount(value));
    private static long SubscriptionReplayWriterWorking(QueueCreationIdentity value) => checked(
        SubscriptionReplayTextWorking(value.AccountId)+SubscriptionReplayTextWorking(value.AccountIncarnationId)+
        SubscriptionReplayTextWorking(value.PrimaryAddress)+SubscriptionReplayTextWorking(value.PrincipalIssuer)+
        SubscriptionReplayTextWorking(value.PrincipalSubject)+SubscriptionReplayTextWorking(value.PrincipalTenantId)+
        SubscriptionReplayTextWorking(value.ImapWriterGeneration)+SubscriptionReplayTextWorking(value.ImapAuthorityDigest));

    private static long SubscriptionReplaySourceWorking(MailSubscriptionReplayControlSource source)
    {
        // Count actual incoming parameter/string destinations, including
        // duplicate occurrences. UTF16+UTF8/native binding destinations are
        // charged separately from the original bounded raw/parser working.
        static long Text(string? value)=>SubscriptionReplayTextWorking(value);
        static long Writer(QueueCreationIdentity value)=>SubscriptionReplayWriterWorking(value);
        var link=source.Link;
        var cost=checked(Text(link.CohortId)+Text(link.BatchId)+Text(link.MembershipFingerprint)+Text(link.ReviewFingerprint)+
            Text(link.DestinationFolderId)+Text(link.DestinationProviderPath)+Text(source.SourceDatabaseEpoch));
        if(source.ReadWitness is { } r)
            cost=checked(cost+Writer(r.Writer)+Text(r.QueueOperationId)+Text(r.PayloadSha256)+Text(r.Source.AccountId)+
                Text(r.Source.AccountIncarnationId)+Text(r.Source.LocalAccountGeneration)+Text(r.Source.MessageId)+
                Text(r.Source.MessageLocalIncarnationToken)+Text(r.SourceFolderId)+Text(r.SourcePlacementGeneration)+
                Text(r.ReviewFingerprint)+Text(r.SourceLocation.FolderProviderPath)+Text(r.SourceLocation.ProviderMessageId));
        if(source.MoveWitness is { } m)
            cost=checked(cost+Writer(m.Writer)+Text(m.QueueOperationId)+Text(m.PayloadSha256)+Text(m.AccountId)+Text(m.MessageId)+
                Text(m.LocalAccountGeneration)+Text(m.LocalIncarnationToken)+Text(m.CommittedPlacementGeneration)+Text(m.DestinationFolderId)+
                Text(m.Route.SourceFolderId)+Text(m.Route.SourceFolderProviderPath)+Text(m.Route.SourceProviderMessageId)+
                Text(m.Route.DestinationFolderProviderPath)+Text(m.CommittedImapSourceLocation?.FolderProviderPath)+
                Text(m.CommittedImapSourceLocation?.ProviderMessageId));
        return checked(cost*4); // SAME strings occur in source, proof, route and UPDATE parameter groups.
    }

    private static OriginalCleaningQueueProof ReadControlProof(MailSubscriptionReadReplayWitness value) =>
        new(value.QueueOperationId,MessageOperationKind.MarkRead,value.Source.AccountId,value.Source.MessageId,
            value.CreatedAtUtc,value.PayloadSha256,value.Writer);
    private static OriginalCleaningQueueProof MoveControlProof(OriginalCleaningReplayWitness value) =>
        new(value.QueueOperationId,value.Kind,value.AccountId,value.MessageId,value.CreatedAtUtc,value.PayloadSha256,value.Writer);

    private async Task<string?> MatchOriginalSubscriptionControlSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction,string epoch,MailSubscriptionReplayControlSource source,
        QueueCreationIdentity? selected,CancellationToken token)
    {
        if(epoch!=source.SourceDatabaseEpoch)return null;
        var read=source.ReadWitness;var move=source.MoveWitness;
        var writer=selected ?? read?.Writer ?? move?.Writer;
        // The no-witness read-only case may establish NotQueued from native
        // cells, but cannot manufacture an eligible queue operation/issuer.
        var account=writer?.AccountId;
        var message=read?.Source.MessageId ?? move?.MessageId;
        var incarnation=read?.Source.MessageLocalIncarnationToken ?? move?.LocalIncarnationToken;
        var generation=read?.Source.LocalAccountGeneration ?? move?.LocalAccountGeneration;
        return await ScalarAsync<string>(connection,"""
            SELECT COALESCE((SELECT CASE WHEN typeof(m.message_id)='text' AND length(m.message_id) BETWEEN 1 AND 1000
                       AND length(CAST(m.message_id AS BLOB))<=4000 THEN m.message_id ELSE NULL END
              FROM mail_cleaning_cohorts p
              JOIN mail_cleaning_cohort_members m ON m.cohort_id=p.id AND m.ordinal=$ordinal
              JOIN mail_cleaning_cohort_batches b ON b.cohort_id=p.id AND b.id=$batch AND m.batch_id=b.id
              JOIN accounts a ON a.id=p.source_account_id
              JOIN account_removal_generations lifetime ON lifetime.account_id=a.id
              LEFT JOIN messages actual ON actual.id=m.message_id AND actual.account_id=a.id
              LEFT JOIN message_row_incarnations incarnation ON incarnation.message_id=actual.id
              LEFT JOIN message_folder_placements placement ON placement.message_id=actual.id
              WHERE p.id=$parent AND p.row_action_format=2 AND b.row_action_format=2
                AND p.phase!='ImportedInert' AND b.phase='Settled'
                AND p.source_epoch=$epoch COLLATE BINARY AND p.owner_account_id=p.source_account_id COLLATE BINARY
                AND p.membership_sha256=$membership COLLATE BINARY AND b.membership_sha256=$membership COLLATE BINARY
                AND b.review_sha256=$review COLLATE BINARY AND b.parent_revision=$revision
                AND b.review_generation=$reviewGeneration AND b.first_ordinal=$first AND b.member_count=$count
                AND p.requested_actions=$actions AND b.destination_folder_id IS $destination
                AND b.destination_provider_path IS $destinationPath
                AND b.file_publication_known=1 AND b.file_retirement_known=1 AND b.physical_settlement_known=1
                AND b.intent_json IS NOT NULL AND b.receipt_json IS NOT NULL
                AND m.cleanup_held=0 AND m.read_cleanup_held=0 AND m.read_provider_cleanup_held=0
                AND m.outcome!='EffectUnconfirmed' AND m.read_local_outcome!='Unconfirmed'
                AND m.read_provider_observation NOT IN('Held','Unconfirmed')
                AND a.is_enabled=1 AND a.account_incarnation_id=p.source_account_incarnation COLLATE BINARY
                AND a.provider_kind=p.source_provider_kind COLLATE BINARY
                AND lifetime.generation=p.source_account_generation COLLATE BINARY
                AND ($account IS NULL OR a.id=$account COLLATE BINARY)
                AND ($message IS NULL OR m.message_id=$message COLLATE BINARY)
                AND ($incarnation IS NULL OR m.message_incarnation=$incarnation COLLATE BINARY)
                AND ($generation IS NULL OR lifetime.generation=$generation COLLATE BINARY)
                AND ($writerIncarnation IS NULL OR a.account_incarnation_id=$writerIncarnation COLLATE BINARY)
                AND ($provider IS NULL OR a.provider_kind=$provider COLLATE BINARY)
                AND ($address IS NULL OR a.primary_address=$address COLLATE BINARY)
                AND ((m.read_queue_operation_id IS NULL AND m.queue_operation_id IS NULL
                       AND NOT EXISTS(SELECT 1 FROM operation_queue q WHERE q.subscription_cohort_id=m.cohort_id
                           AND q.subscription_batch_id=m.batch_id AND q.subscription_member_ordinal=m.ordinal))
                     OR (incarnation.incarnation=m.message_incarnation COLLATE BINARY AND
                         (((p.requested_actions & 2)!=0 AND actual.folder_id=b.destination_folder_id COLLATE BINARY
                            AND placement.generation=m.committed_placement_generation COLLATE BINARY)
                          OR (p.requested_actions=1 AND actual.folder_id=p.source_folder_id COLLATE BINARY
                            AND placement.generation=m.read_source_placement_generation COLLATE BINARY))))
                AND NOT EXISTS(SELECT 1 FROM account_removal_intents removing WHERE removing.account_id=a.id)
                AND NOT EXISTS(SELECT 1 FROM restored_account_reservations restored WHERE restored.account_id=a.id)
              LIMIT 1),'');
            """,token,transaction,("$parent",source.Link.CohortId),("$batch",source.Link.BatchId),("$ordinal",source.Ordinal),
            ("$epoch",source.SourceDatabaseEpoch),("$membership",source.Link.MembershipFingerprint),
            ("$review",source.Link.ReviewFingerprint),("$revision",source.Link.ParentRevision),
            ("$reviewGeneration",source.Link.ReviewGeneration),("$first",source.Link.FirstOrdinal),
            ("$count",source.Link.MemberCount),("$actions",(int)source.Link.Actions),
            ("$destination",source.Link.DestinationFolderId),("$destinationPath",source.Link.DestinationProviderPath),
            ("$account",account),("$message",message),("$incarnation",incarnation),("$generation",generation),
            ("$writerIncarnation",writer?.AccountIncarnationId),("$provider",writer?.ProviderKind.ToString()),
            ("$address",writer?.PrimaryAddress)).ConfigureAwait(false) is {Length:>0} id ? id : null;
    }

    private static async Task<bool> SubscriptionLegHasQueueAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailSubscriptionReplayControlSource source,MailSubscriptionCurrentActionLeg leg,CancellationToken token) =>
        await ScalarAsync<long>(connection,leg==MailSubscriptionCurrentActionLeg.Read ? """
            SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND ordinal=$ordinal
                AND batch_id=$batch AND read_queue_operation_id IS NOT NULL);
            """ : """
            SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND ordinal=$ordinal
                AND batch_id=$batch AND queue_operation_id IS NOT NULL);
            """,token,transaction,("$parent",source.Link.CohortId),("$batch",source.Link.BatchId),("$ordinal",source.Ordinal))!=0;

    private Task<bool> MatchSubscriptionQueueOriginAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailSubscriptionReplayControlSource source,MailSubscriptionCurrentActionLeg leg,OriginalCleaningQueueProof proof,
        CancellationToken token) => MatchSubscriptionQueueOriginAsync(connection,transaction,source,leg,
            proof.QueueOperationId,proof.AccountId,token);

    // Fixed typed-origin relation is shared with the nonactionable recorded
    // reader. No queue proof/witness is manufactured for an unknown outcome.
    private async Task<bool> MatchSubscriptionQueueOriginAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailSubscriptionReplayControlSource source,MailSubscriptionCurrentActionLeg leg,string operationId,string accountId,
        CancellationToken token) => await ScalarAsync<long>(connection,"""
            SELECT EXISTS(SELECT 1 FROM operation_queue q
              JOIN mail_cleaning_cohort_members m ON m.cohort_id=$parent AND m.ordinal=$ordinal AND m.batch_id=$batch
              WHERE q.id=$operation COLLATE BINARY AND q.account_id=$account COLLATE BINARY AND q.message_id=m.message_id
                AND q.subscription_action_format=2 AND q.rules_origin_format=0
                AND q.subscription_cohort_id=$parent AND q.subscription_batch_id=$batch
                AND q.subscription_member_ordinal=$ordinal AND q.subscription_requested_actions=$actions
                AND q.subscription_action_leg=$leg
                AND (CASE WHEN $leg='Read' THEN q.kind='MarkRead' AND q.id=m.read_queue_operation_id
                      AND q.subscription_read_operation_id=m.read_operation_id
                      AND q.subscription_required_read_operation_id IS NULL
                    ELSE q.kind IN('Move','Archive','Delete') AND q.id=m.queue_operation_id
                      AND q.subscription_move_operation_id=m.operation_id
                      AND q.subscription_required_read_operation_id IS CASE WHEN $actions=3 THEN m.read_operation_id ELSE NULL END END)
                AND q.subscription_read_operation_id IS CASE WHEN ($actions & 1)!=0 THEN m.read_operation_id ELSE NULL END
                AND q.subscription_move_operation_id IS CASE WHEN ($actions & 2)!=0 THEN m.operation_id ELSE NULL END);
            """,token,transaction,("$parent",source.Link.CohortId),("$batch",source.Link.BatchId),("$ordinal",source.Ordinal),
            ("$actions",(int)source.Link.Actions),("$leg",leg.ToString()),("$operation",operationId),("$account",accountId))!=0;

    private async Task<string?> ValidateSubscriptionReadControlAsync(SqliteConnection connection,SqliteTransaction transaction,
        MailSubscriptionReplayControlSource source,QueuedMailOperation original,MailSubscriptionReadReplayWitness witness,
        CancellationToken token)
    {
        await RequireQueueCreationIdentityForInsertAsync(connection,transaction,original,token).ConfigureAwait(false);
        var payload=ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(original);
        if(!payload.IsRead || payload.Message!=witness.SourceLocation)return "The recorded Read request changed.";
        var matches=await ScalarAsync<long>(connection,"""
            SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohorts p
              JOIN mail_cleaning_cohort_members m ON m.cohort_id=p.id AND m.ordinal=$ordinal
              JOIN folders source ON source.id=p.source_folder_id AND source.account_id=p.source_account_id
              WHERE p.id=$parent AND m.batch_id=$batch AND p.source_folder_id=$folder COLLATE BINARY
                AND m.read_operation_id=$operation COLLATE BINARY AND m.read_queue_operation_id=$operation COLLATE BINARY
                AND m.read_source_placement_generation=$placement COLLATE BINARY
                AND m.read_local_outcome IN('AlreadyRead','Committed') AND m.read_physical_settlement_known=1
                AND COALESCE(source.provider_path,source.name)=$path COLLATE BINARY
                AND (p.source_provider_kind='ImapSmtp' OR EXISTS(SELECT 1 FROM messages actual
                    WHERE actual.id=m.message_id AND actual.account_id=p.source_account_id
                      AND COALESCE(actual.provider_message_id,actual.id)=$remote COLLATE BINARY))
                AND (p.source_provider_kind!='ImapSmtp' OR EXISTS(SELECT 1 FROM provider_message_locations route
                    WHERE route.account_id=p.source_account_id AND route.message_id=m.message_id
                      AND route.folder_provider_path=$path COLLATE BINARY AND route.provider_message_id=$remote COLLATE BINARY
                      AND route.uid_validity=$uid AND route.pending_operation_id IS NULL AND route.pending_destination_path IS NULL)));
            """,token,transaction,("$parent",source.Link.CohortId),("$batch",source.Link.BatchId),("$ordinal",source.Ordinal),
            ("$folder",witness.SourceFolderId),("$operation",witness.QueueOperationId),("$placement",witness.SourcePlacementGeneration),
            ("$path",witness.SourceLocation.FolderProviderPath),("$remote",witness.SourceLocation.ProviderMessageId),
            ("$uid",witness.SourceLocation.UidValidity)).ConfigureAwait(false);
        return matches==1?null:"The recorded Read source or local transition changed.";
    }

    private async Task<MailSubscriptionReplayLegSummary> ObserveSubscriptionControlLegAsync(SqliteConnection connection,
        SqliteTransaction transaction,MailSubscriptionReplayControlSource source,MailSubscriptionCurrentActionLeg leg,
        OriginalCleaningQueueProof? proof,bool sourceMatched,CancellationToken token)
    {
        if(!sourceMatched)return new(leg,proof?.QueueOperationId,false,true,null);
        var queued=await SubscriptionLegHasQueueAsync(connection,transaction,source,leg,token).ConfigureAwait(false);
        if(!queued)
        {
            // A vanished expected original is not a NotQueued observation.
            if(proof is not null)return new(leg,proof.QueueOperationId,false,true,null);
            var noQueueShape=await ScalarAsync<long>(connection,leg==MailSubscriptionCurrentActionLeg.Read ? """
                SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_members m JOIN mail_cleaning_cohorts p ON p.id=m.cohort_id
                    WHERE m.cohort_id=$parent AND m.ordinal=$ordinal AND m.batch_id=$batch AND m.read_queue_operation_id IS NULL
                      AND (m.read_local_outcome IN('Unentered','Excluded','NoEffect') OR
                           p.source_provider_kind NOT IN('ImapSmtp','Gmail','MicrosoftGraph') AND m.read_local_outcome IN('AlreadyRead','Committed') AND m.read_physical_settlement_known=1)
                      AND NOT EXISTS(SELECT 1 FROM operation_queue q WHERE q.subscription_cohort_id=m.cohort_id
                          AND q.subscription_batch_id=m.batch_id AND q.subscription_member_ordinal=m.ordinal AND q.subscription_action_leg='Read'));
                """ : """
                SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_members m JOIN mail_cleaning_cohorts p ON p.id=m.cohort_id
                    WHERE m.cohort_id=$parent AND m.ordinal=$ordinal AND m.batch_id=$batch AND m.queue_operation_id IS NULL
                      AND (m.outcome IN('Unentered','Excluded','NoEffect') OR
                           p.source_provider_kind NOT IN('ImapSmtp','Gmail','MicrosoftGraph') AND m.outcome='LocalCommitted' AND m.physical_settlement_known=1)
                      AND NOT EXISTS(SELECT 1 FROM operation_queue q WHERE q.subscription_cohort_id=m.cohort_id
                          AND q.subscription_batch_id=m.batch_id AND q.subscription_member_ordinal=m.ordinal AND q.subscription_action_leg='Move'));
                """,token,transaction,("$parent",source.Link.CohortId),("$batch",source.Link.BatchId),("$ordinal",source.Ordinal)).ConfigureAwait(false);
            return new(leg,null,noQueueShape==1,false,null);
        }
        if(proof is null || !await MatchSubscriptionQueueOriginAsync(connection,transaction,source,leg,proof,token).ConfigureAwait(false))
            return new(leg,proof?.QueueOperationId,false,true,null);
        var observed=await ReadExactOriginalCleaningQueueRowAsync(connection,proof,transaction,token).ConfigureAwait(false);
        return new(leg,proof.QueueOperationId,observed is not null,true,observed?.Summary);
    }

    public Task<IReadOnlyList<MailSubscriptionReplayRowSummary>> ReadExactOriginalSubscriptionReplaySummaryPageAsync(
        IReadOnlyList<MailSubscriptionReplayControlSource> sources,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var count=sources.Count;
        if(count is <1 or >SubscriptionReplayRowsPerPage)throw new ArgumentException("One bounded original sync page is required.",nameof(sources));
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:checked(32768+count*2L*SubscriptionReplayLegWorking)))throw InvalidFrozenCleaningProjection();
        var page=new MailSubscriptionReplayControlSource[count];
        for(var at=0;at<count;at++)
        {
            page[at]=sources[at];
            if(!ValidSubscriptionReplayControlSource(page[at]))throw new ArgumentException("An exact original sync source is required.",nameof(sources));
            if(!admission.Charge(workingBytes:SubscriptionReplaySourceWorking(page[at])))throw InvalidFrozenCleaningProjection();
        }
        if(sources.Count!=count)throw new ArgumentException("The original sync page changed.",nameof(sources));
        return Task.Run(()=>RunLocalProfileTransactionAsync<IReadOnlyList<MailSubscriptionReplayRowSummary>>(write:false,
            async(connection,transaction,epoch,cancellation)=>
            {
                var rows=new MailSubscriptionReplayRowSummary[count];
                for(var at=0;at<count;at++)
                {
                    var source=page[at];
                    var id=await MatchOriginalSubscriptionControlSourceAsync(connection,transaction,epoch,source,null,cancellation).ConfigureAwait(false);
                    var read=MailSubscriptionCurrentActionsFormat.HasRead(source.Link.Actions)
                        ?await ObserveSubscriptionControlLegAsync(connection,transaction,source,MailSubscriptionCurrentActionLeg.Read,
                            source.ReadWitness is null?null:ReadControlProof(source.ReadWitness),id is not null,cancellation).ConfigureAwait(false):null;
                    var move=MailSubscriptionCurrentActionsFormat.HasMove(source.Link.Actions)
                        ?await ObserveSubscriptionControlLegAsync(connection,transaction,source,MailSubscriptionCurrentActionLeg.Move,
                            source.MoveWitness is null?null:MoveControlProof(source.MoveWitness),id is not null,cancellation).ConfigureAwait(false):null;
                    rows[at]=new(source.Ordinal,id ?? string.Empty,read,move);
                }
                return rows;
            },token,configureConnection:null,acknowledgedCleanup:(_,errors)=>new AggregateException(errors),
            commitUncertain:error=>error,unavailableIdentityMessage:"The original sync source is unavailable."),token);
    }

    public async Task<MailSubscriptionReplayRowTransitionResult> ChangeOriginalSubscriptionReplayWithEffectAsync(
        MailSubscriptionReplayTransitionRequest request,IQueueCreationIdentityAdmission admission,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(admission);
        if(!ValidSubscriptionReplayControlSource(request.Source) || !Enum.IsDefined(request.Transition))
            throw new ArgumentException("An exact original sync transition is required.",nameof(request));
        var source=request.Source;var selected=admission.Identity;
        if(source.ReadWitness is { } read && read.Writer!=selected || source.MoveWitness is { } move && move.Writer!=selected)
            throw new ArgumentException("The original selected writer changed.",nameof(admission));
        var working=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!working.Charge(workingBytes:checked(32768+2*SubscriptionReplayLegWorking+SubscriptionReplaySourceWorking(source))))throw InvalidFrozenCleaningProjection();
        MailSubscriptionReplayRowTransitionResult? known=null;var entered=false;
        var readEntered=false;var moveEntered=false;
        MailSubscriptionReplayLegTransitionResult? readObserved=null,moveObserved=null;
        var fallbackMessage=source.ReadWitness?.Source.MessageId ?? source.MoveWitness?.MessageId ?? string.Empty;
        MailSubscriptionReplayLegTransitionResult Held(MailSubscriptionCurrentActionLeg leg,MailSubscriptionReplayControlOutcome outcome,
            string? id=null,bool cleanup=false) =>new(leg,id,outcome,null,cleanup,"Review the exact saved sync result.");
        MailSubscriptionReplayLegTransitionResult FallbackLeg(MailSubscriptionCurrentActionLeg leg,
            MailSubscriptionReplayLegTransitionResult? observed,bool legEntered,string? id,
            MailSubscriptionReplayControlOutcome outcome,bool cleanup) =>
            // A later leg/Commit failure does not erase an earlier nonmutating
            // queue observation. Changed metadata is never acknowledged until
            // the SAME transaction's actual Commit returned.
            observed is not null && observed.Outcome!=MailSubscriptionReplayControlOutcome.Changed
                ?observed:Held(leg,legEntered?outcome:MailSubscriptionReplayControlOutcome.Held,id,cleanup);
        MailSubscriptionReplayRowTransitionResult Fallback(MailSubscriptionReplayControlOutcome outcome,bool cleanup) =>
            new(source.Ordinal,fallbackMessage,request.Transition,
                MailSubscriptionCurrentActionsFormat.HasRead(source.Link.Actions)?FallbackLeg(MailSubscriptionCurrentActionLeg.Read,
                    readObserved,readEntered,source.ReadWitness?.QueueOperationId,outcome,cleanup):null,
                MailSubscriptionCurrentActionsFormat.HasMove(source.Link.Actions)?FallbackLeg(MailSubscriptionCurrentActionLeg.Move,
                    moveObserved,moveEntered,source.MoveWitness?.QueueOperationId,outcome,cleanup):null)
                {CleanupHeld=cleanup};
        try
        {
            var issuer=Volatile.Read(ref boundQueueCreationIdentityIssuer) ?? throw new InvalidOperationException("The original selected writer is unavailable.");
            using var retained=issuer.RetainOperation(admission,selected.AccountId);
            return await Task.Run(()=>RunLocalProfileTransactionAsync(write:true,async(connection,transaction,epoch,cancellation)=>
            {
                var message=await MatchOriginalSubscriptionControlSourceAsync(connection,transaction,epoch,source,selected,cancellation).ConfigureAwait(false);
                if(message is null)return Fallback(MailSubscriptionReplayControlOutcome.Held,false);
                async Task<MailSubscriptionReplayLegTransitionResult> Change(MailSubscriptionCurrentActionLeg leg,OriginalCleaningQueueProof? proof)
                {
                    var observed=await ObserveSubscriptionControlLegAsync(connection,transaction,source,leg,proof,true,cancellation).ConfigureAwait(false);
                    if(!observed.ExactOriginalMatched)return Held(leg,MailSubscriptionReplayControlOutcome.Held,proof?.QueueOperationId);
                    if(!observed.HasQueuedOperation)return new(leg,null,MailSubscriptionReplayControlOutcome.NotQueued,null,false,null);
                    var queue=observed.Operation;
                    if(queue is null || proof is null)return Held(leg,MailSubscriptionReplayControlOutcome.Held,proof?.QueueOperationId);
                    if(queue.QueueStatus is "completed" or "cancelled")
                        return new(leg,queue.Id,MailSubscriptionReplayControlOutcome.Terminal,queue.QueueStatus,false,null);
                    if(queue.QueueStatus=="processing" || queue.ReplayLeaseExpiresAt is not null || queue.AttemptCount!=0 || queue.LastAttemptAt is not null)
                        return new(leg,queue.Id,MailSubscriptionReplayControlOutcome.Processing,queue.QueueStatus,false,null);
                    if(queue.RequiresReview || queue.HasConflict || queue.LastError is not null || queue.ReviewGeneration!=0 ||
                        queue.IsAwaitingUndoWindow || queue.UndoPresentationGeneration is not null || !queue.IdentityAvailable)
                        return new(leg,queue.Id,MailSubscriptionReplayControlOutcome.Held,queue.QueueStatus,false,null);
                    var wanted=request.Transition switch {OriginalCleaningReplayTransition.Pause=>"pending",OriginalCleaningReplayTransition.Resume=>"paused",_=>null};
                    if(wanted is not null && queue.QueueStatus!=wanted || queue.QueueStatus is not ("pending" or "paused"))
                        return new(leg,queue.Id,MailSubscriptionReplayControlOutcome.Unchanged,queue.QueueStatus,false,null);
                    if(leg==MailSubscriptionCurrentActionLeg.Move && request.Transition==OriginalCleaningReplayTransition.Resume &&
                        MailSubscriptionCurrentActionsFormat.HasRead(source.Link.Actions) &&
                        await ScalarAsync<long>(connection,"""
                            SELECT EXISTS(SELECT 1 FROM operation_queue q JOIN mail_cleaning_cohort_members m
                                ON m.cohort_id=$parent AND m.ordinal=$ordinal AND m.batch_id=$batch
                                WHERE q.id=m.read_queue_operation_id AND q.subscription_action_leg='Read' AND q.status='cancelled');
                            """,cancellation,transaction,("$parent",source.Link.CohortId),("$batch",source.Link.BatchId),("$ordinal",source.Ordinal)).ConfigureAwait(false)!=0)
                        return new(leg,queue.Id,MailSubscriptionReplayControlOutcome.Held,queue.QueueStatus,false,
                            "The required Read sync was cancelled; the dependent Move remains held.");
                    var row=await ReadExactOriginalCleaningQueueRowAsync(connection,proof,transaction,cancellation).ConfigureAwait(false);
                    if(row is null)return Held(leg,MailSubscriptionReplayControlOutcome.Held,proof.QueueOperationId);
                    var original=new QueuedMailOperation(proof.QueueOperationId,proof.Kind,proof.AccountId,proof.MessageId,proof.CreatedAtUtc,row.Payload,0)
                        {CreationIdentity=proof.Writer};
                    var refusal=leg==MailSubscriptionCurrentActionLeg.Read
                        ?await ValidateSubscriptionReadControlAsync(connection,transaction,source,original,source.ReadWitness!,cancellation).ConfigureAwait(false)
                        :await ValidateOriginalCleaningMoveReplaySourceAsync(connection,transaction,original,source.MoveWitness!,cancellation).ConfigureAwait(false);
                    if(refusal is not null)return Held(leg,MailSubscriptionReplayControlOutcome.Held,proof.QueueOperationId);
                    var changed=await WriteOriginalCleaningReplayStatusAsync(connection,transaction,original,proof.Writer,request.Transition,
                        ()=>{entered=true;if(leg==MailSubscriptionCurrentActionLeg.Read)readEntered=true;else moveEntered=true;},
                        cancellation).ConfigureAwait(false);
                    return new(leg,proof.QueueOperationId,changed?MailSubscriptionReplayControlOutcome.Changed:MailSubscriptionReplayControlOutcome.Held,
                        changed?request.Transition switch {OriginalCleaningReplayTransition.Pause=>"paused",OriginalCleaningReplayTransition.Resume=>"pending",_=>"cancelled"}:queue.QueueStatus,false,null);
                }
                // Same original transaction, not chained public invocations.
                // A terminal/noneligible leg stays intact; each result remains explicit.
                var r=MailSubscriptionCurrentActionsFormat.HasRead(source.Link.Actions)
                    ?await Change(MailSubscriptionCurrentActionLeg.Read,source.ReadWitness is null?null:ReadControlProof(source.ReadWitness)).ConfigureAwait(false):null;
                readObserved=r;
                var m=MailSubscriptionCurrentActionsFormat.HasMove(source.Link.Actions)
                    ?await Change(MailSubscriptionCurrentActionLeg.Move,source.MoveWitness is null?null:MoveControlProof(source.MoveWitness)).ConfigureAwait(false):null;
                moveObserved=m;
                return new MailSubscriptionReplayRowTransitionResult(source.Ordinal,message,request.Transition,r,m);
            },token,configureConnection:null,
                acknowledgedCleanup:(result,failures)=>new SubscriptionReplayAcknowledgedCleanupException(result,failures),
                commitUncertain:error=>new SubscriptionReplayCommitUncertainException(error),
                unavailableIdentityMessage:"The original sync source is unavailable.",retainCommitted:result=>known=result),token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(!entered && known is null){throw;}
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            if(error is SubscriptionReplayAcknowledgedCleanupException acknowledged)known=acknowledged.Known;
            if(known is not null)return known with {CleanupHeld=true,
                Read=known.Read is { } r?r with {CleanupHeld=true}:null,
                Move=known.Move is { } m?m with {CleanupHeld=true}:null};
            return Fallback(entered?MailSubscriptionReplayControlOutcome.Unconfirmed:MailSubscriptionReplayControlOutcome.Held,true);
        }
    }
}
