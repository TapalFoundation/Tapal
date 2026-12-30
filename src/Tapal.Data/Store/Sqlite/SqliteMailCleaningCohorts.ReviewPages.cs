// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<MailCleaningCohortResult> RecordOriginalMailingListFrozenReviewAsync(
        OriginalMailingListFrozenPageReview review,CancellationToken cancellationToken)
    {
        // The page is bounded before copying any caller-backed collection. The
        // original worker still owns the complete SQL/native/codec operation.
        ArgumentNullException.ThrowIfNull(review);
        var captured=CaptureFrozenCleaningReview(review);
        return RunFrozenCleaningCommandAsync(captured.Page.Cohort.Id,
            async (connection,transaction,epoch,admission,token)=>
        {
            var policy=MailCleaningCohortStorageFormat.SelectedBudget;
            var proposed=captured.Page.Cohort;
            var parent=await ReadFrozenCleaningParentAsync(connection,transaction,proposed.Id,admission,token).ConfigureAwait(false);
            if(parent is null)return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable,null,policy);
            if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.ImportedInert,parent,policy);
            if(parent.Phase!=MailCleaningCohortPhase.Reviewing || parent.Revision!=proposed.Revision ||
                parent.Revision==long.MaxValue || parent.ReviewGeneration!=proposed.ReviewGeneration ||
                parent.UsesPublishedHeaders!=captured.UsesPublishedHeaders ||
                parent.SourceDatabaseEpoch!=epoch || parent.MembershipFingerprint!=proposed.MembershipFingerprint ||
                !await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,token).ConfigureAwait(false))
                return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
            if(captured.RequiresSmallerPage)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.CapacityHeld,parent,policy);
            if(!admission.Charge(workingBytes:captured.CopiedReferenceBytes))throw InvalidFrozenCleaningProjection();
            var members=await ReadFrozenCleaningMembersAsync(connection,transaction,parent.Id,
                captured.Page.FirstOrdinal,captured.Members.Count,admission,token).ConfigureAwait(false);
            var output=new OriginalCleaningOutputAdmission {IncludePublishedHeaders=parent.UsesPublishedHeaders,
                ReadSourceAdmission=parent.RowActionFormat==2 && MailSubscriptionCurrentActionsFormat.HasRead(parent.CurrentActions)?admission:null};
            if(!admission.Charge(workingBytes:members.Count*256L))throw InvalidFrozenCleaningProjection();
            var accepted=new (long Ordinal,MailCleaningMemberReview State,string Fingerprint)[members.Count];
            for(var at=0;at<members.Count;at++)
            {
                var member=members[at];var supplied=captured.Members[at];
                if(member.Ordinal!=supplied.Ordinal || member.ReviewGeneration!=parent.ReviewGeneration)
                    return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
                var actual=await ReadOriginalCleaningRowAsync(connection,transaction,parent.SourceScope,
                    member.MessageId,member.MessageLocalIncarnationToken,output,token).ConfigureAwait(false);
                string fingerprint;
                if(actual is null)
                {
                    var classification=output.Failure is OriginalMailingListCleaningDisposition.CapacityHeld or
                        OriginalMailingListCleaningDisposition.InvalidStoredProjection or OriginalMailingListCleaningDisposition.Unavailable
                        ? MailCleaningMemberReview.Unknown : MailCleaningMemberReview.ChangedMissing;
                    if(supplied.Review is not null || supplied.Classification!=classification)
                        return FrozenCleaningHeld(MailCleaningCohortDisposition.SourceChanged,parent,policy);
                    fingerprint=MailCleaningCohortStorageFormat.CreateAbsentReviewFingerprint(parent,member,classification);
                }
                else
                {
                    var observed=supplied.Review;
                    if(observed is null || observed.Row.Source!=actual.Source ||
                        observed.Row.ContentWitness!=actual.ContentWitness || observed.Row.RawPointerWitness!=actual.RawPointerWitness ||
                        observed.Row.RawMimeSha256!=actual.RawMimeSha256 ||
                        !MailCleaningCohortStorageFormat.SameReviewedSummary(observed.Row.Summary,actual.Summary))
                        return FrozenCleaningHeld(MailCleaningCohortDisposition.SourceChanged,parent,policy);
                    var headers=observed.ProtectionHeaders;
                    if(headers is not null && (!headers.MatchesBoundedRaw(actual.RawMimeSha256) ||
                        parent.UsesPublishedHeaders && (actual.PublishedProtectionHeaders is not { } published ||
                            published.RawSha256!=headers.RawSha256 || published.ListId!=headers.ListId ||
                            published.ListUnsubscribe!=headers.ListUnsubscribe)))
                        return FrozenCleaningHeld(MailCleaningCohortDisposition.SourceChanged,parent,policy);
                    var textCost=checked((long)actual.Summary.From.Length+actual.Summary.Subject.Length+
                        actual.Summary.BodyPreview.Length+(headers?.ListId.Length??0)+(headers?.ListUnsubscribe.Length??0)+512);
                    // The original risk helper constructs one combined string.
                    // Charge it, the fixed digest scratch and output before either factory.
                    if(!admission.Charge(workingBytes:checked(textCost*4+8192)))
                        return FrozenCleaningHeld(MailCleaningCohortDisposition.CapacityHeld,parent,policy);
                    var classification=headers is null?MailCleaningMemberReview.Unknown:
                        OriginalCleaningProtectionPolicy.RiskFlags(actual.Summary,headers).Count!=0?
                            MailCleaningMemberReview.Protected:MailCleaningMemberReview.Eligible;
                    if(classification!=supplied.Classification)
                        return FrozenCleaningHeld(MailCleaningCohortDisposition.SourceChanged,parent,policy);
                    if(parent.RowActionFormat==2 && MailSubscriptionCurrentActionsFormat.HasRead(parent.CurrentActions) &&
                        actual.ReadSource!=supplied.Review!.Row.ReadSource)
                        return FrozenCleaningHeld(MailCleaningCohortDisposition.SourceChanged,parent,policy);
                    fingerprint=parent.RowActionFormat==2?MailSubscriptionCurrentActionsFormat.CreateReviewFingerprint(parent.CurrentActions,parent.SourceScope,epoch,
                        member.Ordinal,actual,headers,parent.UsesPublishedHeaders):MailCleaningCohortStorageFormat.CreateReviewFingerprint(parent.SourceScope,epoch,
                        member.Ordinal,actual,headers,parent.UsesPublishedHeaders);
                }
                if(member.Review!=MailCleaningMemberReview.Unreviewed &&
                    (member.Review!=supplied.Classification || member.ReviewFingerprint!=fingerprint))
                    return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
                accepted[at]=(member.Ordinal,supplied.Classification,fingerprint);
            }
            // Only a fully revalidated page is published. A late changed row
            // leaves every earlier coordinate untouched in this transaction.
            foreach(var acceptedRow in accepted)
            {
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE mail_cleaning_cohort_members SET review_state=$state,review_sha256=$root,
                        outcome=CASE WHEN $currentMove=1 AND outcome='Excluded' AND operation_id IS NULL AND $state='Eligible' THEN 'Unentered'
                                     WHEN outcome='Unentered' AND $state!='Eligible' THEN 'Excluded' ELSE outcome END,
                        read_local_outcome=CASE WHEN $currentRead=1 AND read_local_outcome='Excluded' AND read_operation_id IS NULL AND $state='Eligible' THEN 'Unentered'
                                               WHEN read_local_outcome='Unentered' AND $state!='Eligible' THEN 'Excluded' ELSE read_local_outcome END
                    WHERE cohort_id=$parent AND ordinal=$ordinal AND review_generation=$generation;
                    ""","The exact frozen review coordinate changed.",token,
                    ("$state",acceptedRow.State.ToString()),("$root",acceptedRow.Fingerprint),("$parent",parent.Id),
                    ("$ordinal",acceptedRow.Ordinal),("$generation",parent.ReviewGeneration),
                    ("$currentRead",parent.RowActionFormat==2 && MailSubscriptionCurrentActionsFormat.HasRead(parent.CurrentActions)?1:0),
                    ("$currentMove",parent.RowActionFormat==2 && MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions)?1:0)).ConfigureAwait(false);
            }
            await ExecuteNonQueryAsync(connection,"""
                UPDATE mail_cleaning_cohorts SET
                    reviewed_count=(SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$id AND review_state!='Unreviewed'),
                    eligible_count=(SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$id AND review_state='Eligible'),
                    protected_count=(SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$id AND review_state='Protected'),
                    unknown_count=(SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$id AND review_state='Unknown'),
                    changed_count=(SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$id AND review_state='ChangedMissing'),
                    revision=revision+1 WHERE id=$id AND revision=$revision;
                """,token,transaction,("$id",parent.Id),("$revision",parent.Revision)).ConfigureAwait(false);
            var current=await ReadFrozenCleaningParentAsync(connection,transaction,parent.Id,admission,token).ConfigureAwait(false)
                ?? throw InvalidFrozenCleaningProjection();
            if(current.Counts.Reviewed==current.Counts.Frozen)
            {
                var root=await ComputeFrozenCleaningReviewRootAsync(connection,transaction,current,admission,token).ConfigureAwait(false);
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE mail_cleaning_cohorts SET phase='ReviewComplete',review_sha256=$root
                    WHERE id=$id AND revision=$revision AND phase='Reviewing';
                    ""","The complete frozen review changed.",token,("$root",root),("$id",parent.Id),
                    ("$revision",current.Revision)).ConfigureAwait(false);
            }
            await RefreshFrozenCleaningFieldChargesAsync(connection,transaction,parent.Id,token).ConfigureAwait(false);
            var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false);
            RequireFrozenCleaningUsageWithinPolicy(usage,policy);
            current=await ReadFrozenCleaningParentAsync(connection,transaction,parent.Id,admission,token).ConfigureAwait(false)
                ?? throw InvalidFrozenCleaningProjection();
            return new(MailCleaningCohortDisposition.Complete,current,FrozenCapacity(policy,usage,0,0,0));
        },cancellationToken);
    }

    private sealed record CapturedFrozenCleaningReview(OriginalMailingListFrozenPage Page,
        bool UsesPublishedHeaders,IReadOnlyList<OriginalMailingListFrozenReviewedMember> Members,
        bool RequiresSmallerPage,long CopiedReferenceBytes);

    private static CapturedFrozenCleaningReview CaptureFrozenCleaningReview(OriginalMailingListFrozenPageReview review)
    {
        var page=review.Page ?? throw new ArgumentException("The exact frozen page is required.");
        if(page.Members.Count is <1 or >MailCleaningCohortStorageFormat.MaximumChildRows ||
            page.Members.Count!=review.Members.Count || page.FirstOrdinal<0 ||
            page.FirstOrdinal>page.Cohort.Counts.Frozen-page.Members.Count)
            throw new ArgumentException("The complete bounded review interval is required.");
        var count=review.Members.Count;long references=checked(count*256L+8192);
        var inputAdmission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!inputAdmission.Charge(workingBytes:references))throw new ArgumentException("The original review capture is too large.");
        var rows=new OriginalMailingListFrozenReviewedMember[count];
        for(var at=0;at<count;at++)
        {
            var input=review.Members[at];
            if(input.Ordinal!=page.FirstOrdinal+at || input.Classification==MailCleaningMemberReview.Unreviewed ||
                !Enum.IsDefined(input.Classification))throw new ArgumentException("The exact classified review interval is required.");
            if(input.Review is not { } observed){rows[at]=input;continue;}
            var summary=observed.Row.Summary;
            var limit=SelectedOriginalMessageReadLimits.Default.MaximumRecipientsPerList;
            if(summary.To is null || summary.Cc is null || summary.To.Count>limit || summary.Cc.Count>limit)
                throw new ArgumentException("The original bounded recipient projection is required.");
            var referenceBytes=16L*(summary.To.Count+summary.Cc.Count);
            if(!inputAdmission.Charge(workingBytes:referenceBytes))throw new ArgumentException("The original review capture is too large.");
            references=checked(references+referenceBytes);
            var captured=observed.Row with {Summary=summary with {To=Array.AsReadOnly(summary.To.ToArray()),
                Cc=Array.AsReadOnly(summary.Cc.ToArray())}};
            rows[at]=input with {Review=observed with {Row=captured,RiskFlags=Array.Empty<string>()}};
        }
        // The source/member lists are not consumed after this capture: only the
        // immutable parent, interval and copied review rows enter the command.
        return new(page with {Members=Array.AsReadOnly(page.Members.ToArray()),CurrentRows=[]},
            review.UsesPublishedHeaders,Array.AsReadOnly(rows),review.RequiresSmallerPage,references);
    }

    private async Task<string> ComputeFrozenCleaningReviewRootAsync(SqliteConnection connection,
        SqliteTransaction transaction,OriginalMailingListFrozenCohort parent,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        if(!admission.Charge(workingBytes:16384))throw InvalidFrozenCleaningProjection();
        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        using var hash=new MailCleaningCohortStorageFormat.Fingerprint("tapal:mail-cleaning-complete-review:v1");
        hash.Text(parent.Id);hash.Text(parent.MembershipFingerprint);hash.Number(parent.ReviewGeneration);
        hash.Flag(parent.UsesPublishedHeaders);hash.Number(parent.Counts.Frozen);
        var command=connection.CreateCommand();
        await using var physicalCommand=RetainProfileSqlResource(command);
        command.Transaction=transaction;
        command.CommandText="""
            SELECT typeof(ordinal),ordinal,typeof(review_generation),review_generation,
                typeof(review_state),length(CAST(review_state AS BLOB)),CAST(review_state AS BLOB),
                typeof(review_sha256),length(CAST(review_sha256 AS BLOB)),CAST(review_sha256 AS BLOB)
            FROM mail_cleaning_cohort_members WHERE cohort_id=$id COLLATE BINARY ORDER BY ordinal;
            """;
        try
        {
            AddParameter(command,"$id",parent.Id);
            var reader=await AcquireProfileSqlPhysicalResourceAsync(()=>command.ExecuteReaderAsync(token)).ConfigureAwait(false);
            await using var physicalReader=RetainProfileSqlResource(reader);
            try
            {
                long ordinal=0;
                while(await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if(ordinal>=parent.Counts.Frozen || FrozenCleaningStoredInteger(reader,0)!=ordinal ||
                        FrozenCleaningStoredInteger(reader,2)!=parent.ReviewGeneration)throw InvalidFrozenCleaningProjection();
                    var state=FrozenCleaningStoredText(reader,4,32,encoding,admission)!;
                    var fingerprint=FrozenCleaningStoredText(reader,7,64,encoding,admission)!;
                    if(state is not ("Eligible" or "Protected" or "Unknown" or "ChangedMissing") ||
                        !MailCleaningCohortStorageFormat.IsHash(fingerprint))throw InvalidFrozenCleaningProjection();
                    hash.Number(ordinal++);hash.Text(state);hash.Text(fingerprint);
                }
                if(ordinal!=parent.Counts.Frozen)throw InvalidFrozenCleaningProjection();
            }
            catch(Exception error)
            {physicalReader.RecordBodyFailure(error);ProfileMutationDomain.RecordCurrentBodyFailure(error);throw;}
        }
        catch(Exception error)
        {physicalCommand.RecordBodyFailure(error);ProfileMutationDomain.RecordCurrentBodyFailure(error);throw;}
        return hash.Complete();
    }

    public Task<MailCleaningCohortResult> ApproveOriginalMailingListFrozenCohortAsync(string cohortId,
        long expectedRevision,long reviewGeneration,string reviewFingerprint,string destinationFolderId,
        string destinationProviderPath,string destinationDisplayName,CancellationToken cancellationToken)
    {
        if(!OriginalCleaningDurableFormat.IsFolderReference(destinationFolderId) ||
            !OriginalCleaningDurableFormat.IsFolderReference(destinationProviderPath) ||
            !OriginalCleaningBatchPolicy.IsValidDisplayLabel(destinationDisplayName,true) ||
            !MailCleaningCohortStorageFormat.IsHash(reviewFingerprint))
            throw new ArgumentException("The exact reviewed destination and complete review root are required.");
        return ApproveOriginalMailingListActionsCoreAsync(cohortId,expectedRevision,reviewGeneration,reviewFingerprint,
            destinationFolderId,destinationProviderPath,destinationDisplayName,1,cancellationToken);
    }

    public Task<MailCleaningCohortResult> ApproveOriginalMailingListCurrentActionsAsync(string cohortId,
        long expectedRevision,long reviewGeneration,string reviewFingerprint,string? destinationFolderId,
        string? destinationProviderPath,string? destinationDisplayName,CancellationToken cancellationToken)
    {
        if(!MailCleaningCohortStorageFormat.IsHash(reviewFingerprint) ||
            !((destinationFolderId is null && destinationProviderPath is null && destinationDisplayName is null) ||
              (OriginalCleaningDurableFormat.IsFolderReference(destinationFolderId) && OriginalCleaningDurableFormat.IsFolderReference(destinationProviderPath) &&
               OriginalCleaningBatchPolicy.IsValidDisplayLabel(destinationDisplayName,true))))
            throw new ArgumentException("The complete reviewed action choices are required.");
        return ApproveOriginalMailingListActionsCoreAsync(cohortId,expectedRevision,reviewGeneration,reviewFingerprint,
            destinationFolderId,destinationProviderPath,destinationDisplayName,2,cancellationToken);
    }

    private Task<MailCleaningCohortResult> ApproveOriginalMailingListActionsCoreAsync(string cohortId,long expectedRevision,
        long reviewGeneration,string reviewFingerprint,string? destinationFolderId,string? destinationProviderPath,
        string? destinationDisplayName,int requiredFormat,CancellationToken cancellationToken)
    {
        return RunFrozenCleaningCommandAsync(cohortId,async (connection,transaction,epoch,admission,token)=>
        {
            var policy=MailCleaningCohortStorageFormat.SelectedBudget;
            var parent=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,token).ConfigureAwait(false);
            if(parent is null)return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable,null,policy);
            if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.ImportedInert,parent,policy);
            var move=requiredFormat==1 || MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions);
            if(parent.RowActionFormat!=requiredFormat || (move!=(destinationFolderId is not null)) ||
                parent.Counts.Eligible==0 || parent.Phase!=MailCleaningCohortPhase.ReviewComplete || parent.Revision!=expectedRevision ||
                parent.Revision==long.MaxValue || parent.ReviewGeneration!=reviewGeneration ||
                parent.ReviewFingerprint!=reviewFingerprint || parent.SourceDatabaseEpoch!=epoch ||
                !await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,token).ConfigureAwait(false))
                return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
            var root=await ComputeFrozenCleaningReviewRootAsync(connection,transaction,parent,admission,token).ConfigureAwait(false);
            if(root!=reviewFingerprint)return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
            if(move)
            {
            var routes=await ReadOriginalCleaningRoutesInSnapshotAsync(connection,transaction,parent.SourceScope,
                destinationFolderId!,new OriginalCleaningOutputAdmission(),token).ConfigureAwait(false);
            var destination=routes.Folders.SingleOrDefault(folder=>folder.Id==destinationFolderId);
            if(routes.Disposition!=OriginalMailingListCleaningDisposition.Complete || routes.DatabaseEpoch!=epoch ||
                destination is null || (destination.ProviderPath??destination.Name)!=destinationProviderPath || destination.Name!=destinationDisplayName)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.SourceChanged,parent,policy);
            }
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohorts SET phase='Approved',revision=revision+1,
                    destination_folder_id=$destination,destination_provider_path=$path,destination_display_name=$label
                WHERE id=$id AND revision=$revision AND phase='ReviewComplete';
                ""","The complete Cleaning consent changed.",token,("$destination",destinationFolderId),
                ("$path",destinationProviderPath),("$label",destinationDisplayName),("$id",cohortId),
                ("$revision",expectedRevision)).ConfigureAwait(false);
            await RefreshFrozenCleaningFieldChargesAsync(connection,transaction,cohortId,token).ConfigureAwait(false);
            var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false);
            RequireFrozenCleaningUsageWithinPolicy(usage,policy);
            var current=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,token).ConfigureAwait(false)
                ?? throw InvalidFrozenCleaningProjection();
            return new(MailCleaningCohortDisposition.Complete,current,FrozenCapacity(policy,usage,0,0,0));
        },cancellationToken);
    }

    public Task<MailCleaningCohortResult> SetOriginalMailingListFrozenPauseAsync(string cohortId,
        long expectedRevision,bool stopRemaining,CancellationToken cancellationToken) =>
        SetFrozenCleaningPhaseAsync(cohortId,expectedRevision,stopRemaining?MailCleaningCohortPhase.Terminal:MailCleaningCohortPhase.Paused,cancellationToken);

    public Task<MailCleaningCohortResult> HoldOriginalMailingListFrozenCohortAsync(string cohortId,long expectedRevision,CancellationToken token) =>
        SetFrozenCleaningPhaseAsync(cohortId,expectedRevision,MailCleaningCohortPhase.Held,token);

    private Task<MailCleaningCohortResult> SetFrozenCleaningPhaseAsync(string cohortId,long expectedRevision,
        MailCleaningCohortPhase phase,CancellationToken cancellationToken) =>
        RunFrozenCleaningCommandAsync(cohortId,async (connection,transaction,epoch,admission,token)=>
        {
            var policy=MailCleaningCohortStorageFormat.SelectedBudget;
            var parent=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,token).ConfigureAwait(false);
            if(parent is null)return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable,null,policy);
            if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.ImportedInert,parent,policy);
            if(parent.Revision!=expectedRevision || parent.Revision==long.MaxValue)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
            // No receipt, entry, outcome, or remaining coordinate is erased.
            // In-flight original tasks retain their true result; this blocks
            // subsequent entry without pretending to undo a committed Move.
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohorts SET phase=$phase,revision=revision+1
                WHERE id=$id AND revision=$revision;
                ""","The saved Cleaning stop changed.",token,("$phase",phase.ToString()),
                ("$id",cohortId),("$revision",expectedRevision)).ConfigureAwait(false);
            await RefreshFrozenCleaningFieldChargesAsync(connection,transaction,cohortId,token).ConfigureAwait(false);
            var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false);
            RequireFrozenCleaningUsageWithinPolicy(usage,policy);
            var current=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,token).ConfigureAwait(false)
                ?? throw InvalidFrozenCleaningProjection();
            return new(MailCleaningCohortDisposition.Complete,current,FrozenCapacity(policy,usage,0,0,0));
        },cancellationToken);
}
