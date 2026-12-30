// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private Task<T> RunFrozenCleaningReadAsync<T>(
        Func<SqliteConnection,SqliteTransaction,string,MailCleaningCohortStorageAdmission,CancellationToken,Task<T>> body,
        CancellationToken token,MailCleaningCohortStorageAdmission? prepaid=null,bool requireCleanObservation=false,
        OriginalReadRetirementObservation? originalReadRetirement=null)
    {
        var admission=prepaid ?? new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:32768))throw InvalidFrozenCleaningProjection();
        return Task.Run(()=>
        {
            originalReadRetirement?.Enter(); // Before the exact lower factory.
            return RunLocalProfileTransactionAsync(write:false,
            (connection,transaction,epoch,cancellation)=>body(connection,transaction,epoch,admission,cancellation),token,
            configureConnection:null,acknowledgedCleanup:(_,failures)=>requireCleanObservation?
                new IOException("The original subscription observation did not retire cleanly.",failures.FirstOrDefault()):null,
            commitUncertain:static error=>error,
            unavailableIdentityMessage:"The original frozen Cleaning database identity is unavailable.",
            originalReadRetirement:originalReadRetirement);
        },token);
    }

    public Task<OriginalMailingListFrozenCohort?> ReadOriginalMailingListFrozenCohortAsync(
        string cohortId,CancellationToken token) => RunFrozenCleaningReadAsync(
            (connection,transaction,epoch,admission,cancellation)=>
                ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,cancellation),token);

    public Task<IReadOnlyList<OriginalMailingListFrozenCohort>> ListOriginalMailingListFrozenCohortsAsync(
        string ownerAccountId,string? afterCohortId,int count,CancellationToken token)
    {
        if(!IsExactMailSourceLifetimeId(ownerAccountId) ||
            afterCohortId is not null && !MailCleaningCohortStorageFormat.IsCanonicalId(afterCohortId) ||
            count is <1 or >MailCleaningCohortStorageFormat.MaximumChildRows)
            throw new ArgumentException("A bounded original Cleaning history page is required.");
        return RunFrozenCleaningReadAsync<IReadOnlyList<OriginalMailingListFrozenCohort>>(async (connection,transaction,epoch,admission,cancellation)=>
        {
            if(!admission.Charge(workingBytes:checked(count*128L+8192)))throw InvalidFrozenCleaningProjection();
            var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,cancellation).ConfigureAwait(false);
            var ids=await ReadLocalProfileRowsAsync(connection,transaction,"""
                SELECT typeof(id),length(CAST(id AS BLOB)),CAST(id AS BLOB) FROM mail_cleaning_cohorts
                WHERE owner_account_id=$owner COLLATE BINARY AND ($after IS NULL OR id>$after COLLATE BINARY)
                ORDER BY id COLLATE BINARY LIMIT $count;
                """,reader=>FrozenCleaningStoredText(reader,0,32,encoding,admission)!,count,cancellation,
                ("$owner",ownerAccountId),("$after",afterCohortId),("$count",count)).ConfigureAwait(false);
            var rows=new List<OriginalMailingListFrozenCohort>(ids.Count);
            foreach(var id in ids)
                rows.Add(await ReadFrozenCleaningParentAsync(connection,transaction,id,admission,cancellation).ConfigureAwait(false)
                    ?? throw InvalidFrozenCleaningProjection());
            return Array.AsReadOnly(rows.ToArray());
        },token);
    }

    public Task<OriginalMailingListFrozenPage> ReadOriginalMailingListFrozenPageAsync(
        string cohortId,long expectedRevision,long firstOrdinal,int count,CancellationToken token)
    {
        if(!MailCleaningCohortStorageFormat.IsCanonicalId(cohortId) || firstOrdinal<0 ||
            count is <1 or >MailCleaningCohortStorageFormat.MaximumChildRows || firstOrdinal>long.MaxValue-count)
            throw new ArgumentException("A complete bounded frozen Cleaning interval is required.");
        return RunFrozenCleaningReadAsync(async (connection,transaction,epoch,admission,cancellation)=>
        {
            var parent=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,cancellation).ConfigureAwait(false)
                ?? throw InvalidFrozenCleaningProjection();
            if(parent.Revision!=expectedRevision || firstOrdinal>parent.Counts.Frozen-count)
                throw new InvalidOperationException("The frozen Cleaning page revision or interval changed.");
            if(!admission.Charge(workingBytes:checked(count*256L+8192)))throw InvalidFrozenCleaningProjection();
            var members=await ReadFrozenCleaningMembersAsync(connection,transaction,cohortId,firstOrdinal,count,admission,cancellation).ConfigureAwait(false);
            var currentRows=new List<OriginalMailingListFrozenSourceObservation>(count);
            var output=new OriginalCleaningOutputAdmission {IncludePublishedHeaders=parent.UsesPublishedHeaders,
                ReadSourceAdmission=parent.RowActionFormat==2 && MailSubscriptionCurrentActionsFormat.HasRead(parent.CurrentActions)?admission:null};
            var scopeCurrent=parent.Phase!=MailCleaningCohortPhase.ImportedInert && parent.SourceDatabaseEpoch==epoch &&
                await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,cancellation).ConfigureAwait(false);
            foreach(var member in members)
            {
                if(!scopeCurrent)
                {currentRows.Add(new(member.Ordinal,MailCleaningFrozenRowDisposition.Unavailable,null));continue;}
                var row=await ReadOriginalCleaningRowAsync(connection,transaction,parent.SourceScope,
                    member.MessageId,member.MessageLocalIncarnationToken,output,cancellation).ConfigureAwait(false);
                var disposition=row is not null?MailCleaningFrozenRowDisposition.Complete:
                    output.Failure==OriginalMailingListCleaningDisposition.CapacityHeld?MailCleaningFrozenRowDisposition.CapacityHeld:
                    output.Failure==OriginalMailingListCleaningDisposition.InvalidStoredProjection?MailCleaningFrozenRowDisposition.InvalidStoredProjection:
                    output.Failure==OriginalMailingListCleaningDisposition.Unavailable?MailCleaningFrozenRowDisposition.Unavailable:
                    MailCleaningFrozenRowDisposition.ChangedMissing;
                currentRows.Add(new(member.Ordinal,disposition,row));
            }
            return new OriginalMailingListFrozenPage(parent,firstOrdinal,members,Array.AsReadOnly(currentRows.ToArray()))
                {PublishedHeaderChargedCharacters=output.HeaderCharacters};
        },token);
    }

    private async Task<IReadOnlyList<OriginalMailingListFrozenMember>> ReadFrozenCleaningMembersAsync(
        SqliteConnection connection,SqliteTransaction transaction,string cohortId,long first,int count,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        if(!admission.Charge(workingBytes:checked(count*384L+8192)))throw InvalidFrozenCleaningProjection();
        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT typeof(ordinal),ordinal,
                typeof(message_id),length(CAST(message_id AS BLOB)),CAST(message_id AS BLOB),
                typeof(message_incarnation),length(CAST(message_incarnation AS BLOB)),CAST(message_incarnation AS BLOB),
                typeof(review_generation),review_generation,
                typeof(review_state),length(CAST(review_state AS BLOB)),CAST(review_state AS BLOB),
                typeof(review_sha256),length(CAST(review_sha256 AS BLOB)),CAST(review_sha256 AS BLOB),
                typeof(batch_id),length(CAST(batch_id AS BLOB)),CAST(batch_id AS BLOB),
                typeof(outcome),length(CAST(outcome AS BLOB)),CAST(outcome AS BLOB),
                typeof(operation_id),length(CAST(operation_id AS BLOB)),CAST(operation_id AS BLOB),
                typeof(queue_operation_id),length(CAST(queue_operation_id AS BLOB)),CAST(queue_operation_id AS BLOB),
                typeof(committed_placement_generation),length(CAST(committed_placement_generation AS BLOB)),CAST(committed_placement_generation AS BLOB),
                typeof(physical_settlement_known),physical_settlement_known,typeof(cleanup_held),cleanup_held,
                typeof(read_operation_id),length(CAST(read_operation_id AS BLOB)),CAST(read_operation_id AS BLOB),
                typeof(read_local_outcome),length(CAST(read_local_outcome AS BLOB)),CAST(read_local_outcome AS BLOB),
                typeof(read_before_is_read),read_before_is_read,
                typeof(read_source_placement_generation),length(CAST(read_source_placement_generation AS BLOB)),CAST(read_source_placement_generation AS BLOB),
                typeof(read_queue_operation_id),length(CAST(read_queue_operation_id AS BLOB)),CAST(read_queue_operation_id AS BLOB),
                typeof(read_physical_settlement_known),read_physical_settlement_known,typeof(read_cleanup_held),read_cleanup_held,
                typeof(read_provider_observation),length(CAST(read_provider_observation AS BLOB)),CAST(read_provider_observation AS BLOB),
                typeof(read_provider_terminal_known),read_provider_terminal_known,typeof(read_provider_retirement_known),read_provider_retirement_known,
                typeof(read_provider_cleanup_held),read_provider_cleanup_held,
                typeof(read_provider_folder_path),length(CAST(read_provider_folder_path AS BLOB)),CAST(read_provider_folder_path AS BLOB),
                typeof(read_provider_message_id),length(CAST(read_provider_message_id AS BLOB)),CAST(read_provider_message_id AS BLOB),
                typeof(read_provider_uid_validity),read_provider_uid_validity
            FROM mail_cleaning_cohort_members WHERE cohort_id=$id COLLATE BINARY AND ordinal>=$first AND ordinal<$end
            ORDER BY ordinal;
            """,reader=>
            {
                string Text(int at,int max)=>FrozenCleaningStoredText(reader,at,max,encoding,admission)!;
                string? Optional(int at,int max)=>FrozenCleaningStoredText(reader,at,max,encoding,admission,true);
                var stateText=Text(10,32);var outcomeText=Text(19,32);
                if(!Enum.TryParse<MailCleaningMemberReview>(stateText,out var state) || state.ToString()!=stateText ||
                    !Enum.TryParse<MailCleaningMemberOutcome>(outcomeText,out var outcome) || outcome.ToString()!=outcomeText)
                    throw InvalidFrozenCleaningProjection();
                var readOutcome=Text(38,32);var readProvider=Text(53,32);
                if(!Enum.TryParse<MailSubscriptionReadLocalOutcome>(readOutcome,out var localRead) || !Enum.IsDefined(localRead) || localRead.ToString()!=readOutcome ||
                    !Enum.TryParse<MailSubscriptionReadProviderObservation>(readProvider,out var providerRead) || !Enum.IsDefined(providerRead) || providerRead.ToString()!=readProvider)
                    throw InvalidFrozenCleaningProjection();
                var before=FrozenCleaningStoredOptionalInteger(reader,41,0,1);
                var uid=FrozenCleaningStoredOptionalInteger(reader,68,1,uint.MaxValue);
                var readState=new MailSubscriptionCurrentActionMemberState(Optional(35,41),localRead,before is null?null:before==1,
                    Optional(43,32),Optional(46,41),FrozenCleaningStoredInteger(reader,49,0,1)==1,FrozenCleaningStoredInteger(reader,51,0,1)==1,
                    providerRead,FrozenCleaningStoredInteger(reader,56,0,1)==1,FrozenCleaningStoredInteger(reader,58,0,1)==1,
                    FrozenCleaningStoredInteger(reader,60,0,1)==1,Optional(62,4096),Optional(65,4096),uid is null?null:checked((uint)uid.Value));
                if(readState.ReadOperationId is not null && !MailSubscriptionCurrentActionsFormat.IsReadOperationId(readState.ReadOperationId) ||
                    readState.ReadQueueOperationId is not null && readState.ReadQueueOperationId!=readState.ReadOperationId ||
                    readState.ReadSourcePlacementGeneration is not null && !IsValidMessageIncarnation(readState.ReadSourcePlacementGeneration) ||
                    localRead==MailSubscriptionReadLocalOutcome.AlreadyRead && before!=1 || localRead==MailSubscriptionReadLocalOutcome.Committed && before!=0 ||
                    readState.ReadProviderRetirementKnown && !readState.ReadProviderTerminalKnown ||
                    providerRead is MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead &&
                        (readState.ReadQueueOperationId is null || !readState.ReadProviderTerminalKnown || readState.ReadProviderFolderPath is null || readState.ReadProviderMessageId is null))
                    throw InvalidFrozenCleaningProjection();
                var member=new OriginalMailingListFrozenMember(FrozenCleaningStoredInteger(reader,0),Text(2,1000),Text(5,32),
                    FrozenCleaningStoredInteger(reader,8),state,Optional(13,64),Optional(16,32),outcome,
                    Optional(22,40),Optional(25,2048),Optional(28,32),FrozenCleaningStoredInteger(reader,31,0,1)==1,
                    FrozenCleaningStoredInteger(reader,33,0,1)==1) {CurrentActionRead=readState};
                if(!IsExactMailSourceLifetimeId(member.MessageId) || !IsValidMessageIncarnation(member.MessageLocalIncarnationToken) ||
                    member.ReviewFingerprint is not null && !MailCleaningCohortStorageFormat.IsHash(member.ReviewFingerprint) ||
                    member.BatchId is not null && !MailCleaningCohortStorageFormat.IsCanonicalId(member.BatchId) ||
                    member.OperationId is not null && !MailCleaningCohortStorageFormat.IsOperationId(member.OperationId))
                    throw InvalidFrozenCleaningProjection();
                return member;
            },count,token,("$id",cohortId),("$first",first),("$end",first+count)).ConfigureAwait(false);
        if(rows.Count!=count || rows.Where((row,index)=>row.Ordinal!=first+index).Any())throw InvalidFrozenCleaningProjection();
        return Array.AsReadOnly(rows.ToArray());
    }

    // Fixed product projection. Each text's native type/length precedes its
    // original strict zeroing decoder; no second text/SQL reader is introduced.
    private const string FrozenCleaningParentProjection = """
        typeof(id),length(CAST(id AS BLOB)),CAST(id AS BLOB),
        typeof(owner_account_id),length(CAST(owner_account_id AS BLOB)),CAST(owner_account_id AS BLOB),
        typeof(source_epoch),length(CAST(source_epoch AS BLOB)),CAST(source_epoch AS BLOB),
        typeof(source_account_id),length(CAST(source_account_id AS BLOB)),CAST(source_account_id AS BLOB),
        typeof(source_account_incarnation),length(CAST(source_account_incarnation AS BLOB)),CAST(source_account_incarnation AS BLOB),
        typeof(source_account_generation),length(CAST(source_account_generation AS BLOB)),CAST(source_account_generation AS BLOB),
        typeof(source_provider_kind),length(CAST(source_provider_kind AS BLOB)),CAST(source_provider_kind AS BLOB),
        typeof(source_folder_id),length(CAST(source_folder_id AS BLOB)),CAST(source_folder_id AS BLOB),
        typeof(observed_list_id),length(CAST(observed_list_id AS BLOB)),CAST(observed_list_id AS BLOB),
        typeof(membership_sha256),length(CAST(membership_sha256 AS BLOB)),CAST(membership_sha256 AS BLOB),
        typeof(review_sha256),length(CAST(review_sha256 AS BLOB)),CAST(review_sha256 AS BLOB),
        typeof(destination_folder_id),length(CAST(destination_folder_id AS BLOB)),CAST(destination_folder_id AS BLOB),
        typeof(destination_provider_path),length(CAST(destination_provider_path AS BLOB)),CAST(destination_provider_path AS BLOB),
        typeof(destination_display_name),length(CAST(destination_display_name AS BLOB)),CAST(destination_display_name AS BLOB),
        typeof(phase),length(CAST(phase AS BLOB)),CAST(phase AS BLOB),
        typeof(original_cohort_id),length(CAST(original_cohort_id AS BLOB)),CAST(original_cohort_id AS BLOB),
        typeof(original_database_epoch),length(CAST(original_database_epoch AS BLOB)),CAST(original_database_epoch AS BLOB),
        typeof(frozen_count),frozen_count,typeof(folder_count),folder_count,
        typeof(unknown_list_count),unknown_list_count,typeof(revision),revision,
        typeof(review_generation),review_generation,typeof(reviewed_count),reviewed_count,
        typeof(eligible_count),eligible_count,typeof(protected_count),protected_count,
        typeof(unknown_count),unknown_count,typeof(changed_count),changed_count,
        typeof(uses_published_headers),uses_published_headers,typeof(original_revision),original_revision,
        typeof(original_phase),length(CAST(original_phase AS BLOB)),CAST(original_phase AS BLOB)
        """;

    private static string? FrozenCleaningStoredText(SqliteDataReader reader,int at,int maximumCharacters,
        Encoding encoding,MailCleaningCohortStorageAdmission admission,bool optional=false,bool allowEmpty=false)
    {
        var type=reader.GetString(at);
        if(type=="null" && optional && reader.IsDBNull(at+2))return null;
        if(type!="text" || reader.IsDBNull(at+1))throw InvalidFrozenCleaningProjection();
        var length=reader.GetInt64(at+1);
        if(length<(allowEmpty?0:1) || length>4L*maximumCharacters ||
            !admission.Charge(workingBytes:checked(3*length+64)))throw InvalidFrozenCleaningProjection();
        var value=ReadProviderFetchText(reader,at+2,encoding,checked(4*maximumCharacters),checked((int)length));
        if(value is null || value.Length>maximumCharacters)throw InvalidFrozenCleaningProjection();
        return value;
    }

    private static long FrozenCleaningStoredInteger(SqliteDataReader reader,int at,long minimum=0,long maximum=long.MaxValue)
    {
        if(reader.GetString(at)!="integer" || reader.IsDBNull(at+1))throw InvalidFrozenCleaningProjection();
        var value=reader.GetInt64(at+1);
        return value>=minimum && value<=maximum?value:throw InvalidFrozenCleaningProjection();
    }

    private static long? FrozenCleaningStoredOptionalInteger(SqliteDataReader reader,int at,long minimum,long maximum)
    {
        if(reader.GetString(at)=="null" && reader.IsDBNull(at+1))return null;
        return FrozenCleaningStoredInteger(reader,at,minimum,maximum);
    }

    private async Task<OriginalMailingListFrozenCohort?> ReadFrozenCleaningParentAsync(SqliteConnection connection,
        SqliteTransaction transaction,string id,MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        if(!MailCleaningCohortStorageFormat.IsCanonicalId(id))throw InvalidFrozenCleaningProjection();
        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        var parents=await ReadLocalProfileRowsAsync(connection,transaction,
            "SELECT "+FrozenCleaningParentProjection+" FROM mail_cleaning_cohorts WHERE id=$id COLLATE BINARY LIMIT 2;",
            reader =>
            {
                if(!admission.Charge(workingBytes:8192))throw InvalidFrozenCleaningProjection();
                string Text(int at,int maximum=32)=>FrozenCleaningStoredText(reader,at,maximum,encoding,admission)!;
                string? Optional(int at,int maximum=32,bool empty=false)=>FrozenCleaningStoredText(reader,at,maximum,encoding,admission,true,empty);
                var providerText=Text(18,32);var phaseText=Text(42,32);
                if(!Enum.TryParse<MailProviderKind>(providerText,out var provider) || provider.ToString()!=providerText ||
                    !Enum.TryParse<MailCleaningCohortPhase>(phaseText,out var phase) || (!Enum.IsDefined(phase) || phase.ToString()!=phaseText))
                    throw InvalidFrozenCleaningProjection();
                var scope=new OriginalMailingListCleaningScope(Text(9,1000),Text(12),Text(15),provider,
                    Text(21,4096),Text(24,ObservedMailingListIdentity.MaximumCharacters));
                var count=FrozenCleaningStoredInteger(reader,51);var folder=FrozenCleaningStoredInteger(reader,53);
                var unknown=FrozenCleaningStoredInteger(reader,55);var revision=FrozenCleaningStoredInteger(reader,57,1);
                var generation=FrozenCleaningStoredInteger(reader,59);var reviewed=FrozenCleaningStoredInteger(reader,61);
                var eligible=FrozenCleaningStoredInteger(reader,63);var protectedCount=FrozenCleaningStoredInteger(reader,65);
                var unknownReview=FrozenCleaningStoredInteger(reader,67);var changed=FrozenCleaningStoredInteger(reader,69);
                var published=FrozenCleaningStoredInteger(reader,71,0,1)==1;
                var originalPhaseText=Optional(75,32);
                MailCleaningCohortPhase? originalPhase=null;
                if(originalPhaseText is not null)
                {
                    if(!Enum.TryParse<MailCleaningCohortPhase>(originalPhaseText,out var oldPhase) ||
                        !Enum.IsDefined(oldPhase) || oldPhase.ToString()!=originalPhaseText)throw InvalidFrozenCleaningProjection();
                    originalPhase=oldPhase;
                }
                var parent=new OriginalMailingListFrozenCohort(Text(0),Text(3,1000),scope,Text(6),Text(27,64),
                    folder,unknown,new(count,reviewed,eligible,protectedCount,unknownReview,changed,count,0,0,0,0,0,0),
                    revision,generation,Optional(30,64),Optional(33,4096),Optional(36,4096),Optional(39,16384,true),published,phase)
                {OriginalCohortId=Optional(45),OriginalDatabaseEpoch=Optional(48),
                    OriginalRevision=reader.GetString(73)=="null" && reader.IsDBNull(74)?null:FrozenCleaningStoredInteger(reader,73,1),
                    OriginalPhase=originalPhase};
                if(parent.Id!=id || !ValidOriginalCleaningScope(scope) ||
                    !MailCleaningCohortStorageFormat.IsCanonicalId(parent.SourceDatabaseEpoch) ||
                    !MailCleaningCohortStorageFormat.IsHash(parent.MembershipFingerprint) ||
                    parent.ReviewFingerprint is not null && !MailCleaningCohortStorageFormat.IsHash(parent.ReviewFingerprint) ||
                    count>folder || unknown>folder-count || reviewed>count ||
                    eligible+protectedCount+unknownReview+changed!=reviewed)
                    throw InvalidFrozenCleaningProjection();
                return parent;
            },2,token,("$id",id)).ConfigureAwait(false);
        if(parents.Count>1)throw InvalidFrozenCleaningProjection();
        if(parents.Count==0)return null;
        var current=parents[0];
        var variants=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT typeof(row_action_format),row_action_format,typeof(requested_actions),requested_actions
            FROM mail_cleaning_cohorts WHERE id=$id COLLATE BINARY LIMIT 2;
            """, reader=>
            {
                var format=FrozenCleaningStoredInteger(reader,0,1,2);
                var actions=(MailSubscriptionCurrentActions)FrozenCleaningStoredInteger(reader,2,1,3);
                if(format==1 && actions!=MailSubscriptionCurrentActions.Move ||
                    !MailSubscriptionCurrentActionsFormat.IsActions(actions))throw InvalidFrozenCleaningProjection();
                return (Format:checked((int)format),Actions:actions);
            },2,token,("$id",id)).ConfigureAwait(false);
        if(variants.Count!=1)throw InvalidFrozenCleaningProjection();
        current=current with {RowActionFormat=variants[0].Format,CurrentActions=variants[0].Actions};
        // Complete outcome coverage is independent from review classification;
        // cleanup debt never replaces an acknowledged local/queued result.
        var counts=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT count(*),coalesce(sum(outcome='Unentered'),0),coalesce(sum(outcome='Excluded'),0),
                coalesce(sum(outcome='NoEffect'),0),coalesce(sum(outcome='LocalCommitted'),0),
                coalesce(sum(outcome='ProviderQueued'),0),coalesce(sum(outcome='EffectUnconfirmed'),0),
                coalesce(sum(cleanup_held),0)
            FROM mail_cleaning_cohort_members WHERE cohort_id=$id COLLATE BINARY;
            """,r=>(Count:r.GetInt64(0),Unentered:r.GetInt64(1),Excluded:r.GetInt64(2),NoEffect:r.GetInt64(3),
                Local:r.GetInt64(4),Queued:r.GetInt64(5),Unconfirmed:r.GetInt64(6),Cleanup:r.GetInt64(7)),1,token,("$id",id)).ConfigureAwait(false);
        if(counts.Count!=1)throw InvalidFrozenCleaningProjection();var c=counts[0];
        if(c.Count!=current.Counts.Frozen || c.Unentered+c.Excluded+c.NoEffect+c.Local+c.Queued+c.Unconfirmed!=c.Count ||
            c.Cleanup<0 || c.Cleanup>c.Count)throw InvalidFrozenCleaningProjection();
        current=current with {Counts=current.Counts with {Unentered=c.Unentered,Excluded=c.Excluded,NoEffect=c.NoEffect,
            LocalCommitted=c.Local,ProviderQueued=c.Queued,Unconfirmed=c.Unconfirmed,CleanupHeld=c.Cleanup}};
        if(current.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat)
            current=current with {CurrentActionCounts=await ReadSubscriptionActionCountsAsync(connection,transaction,current,admission,token).ConfigureAwait(false)};
        return current;
    }

    private static InvalidDataException InvalidFrozenCleaningProjection() =>
        new("The stored frozen Cleaning projection is unavailable. Preserve its original identities and outcomes.");
}
