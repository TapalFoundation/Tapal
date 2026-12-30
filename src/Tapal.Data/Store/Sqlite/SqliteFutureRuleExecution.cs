// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private ISelectedOriginalFutureProtectionObserver? futureExecutionSecurityObserver;
    public void BindFutureExecutionSecurityObserver(ISelectedOriginalFutureProtectionObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var previous=Interlocked.CompareExchange(ref futureExecutionSecurityObserver,observer,null);
        if(previous is not null && !ReferenceEquals(previous,observer))
            throw new InvalidOperationException("The original future security observer is already bound.");
    }

    public Task<MailFutureRuleExecutionPreparationResult> ReadFutureRuleExecutionPreparationAsync(
        MailFutureRuleExecutionReadRequest request,IRetainedMailRuleDocumentAdmission document,
        IQueueCreationIdentityAdmission account,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(document);ArgumentNullException.ThrowIfNull(account);
        RequireFutureDocumentRequest(request.ExpectedDocumentGeneration,request.ExpectedDocumentFingerprint,request.ExpectedDatabaseEpoch);
        if(!MailFutureRoutingLedgerStorageFormat.Identity(request.ActivationId) || request.ObservedUid==0 ||
            request.ExpectedActivationRevision is <1 or >=long.MaxValue || request.ExpectedWorkRevision is <1 or >=long.MaxValue)
            throw new ArgumentException("Choose one exact positive future UID and revision.");
        // Default/unconfigured hosts do not acquire a counterfeit native issuer
        // or announce readiness. The full effect method repeats genuine admission.
        if(Volatile.Read(ref boundRuleOriginalContinuityIssuer) is null ||
            Volatile.Read(ref futureExecutionSecurityObserver) is null)
            return Task.FromResult(new MailFutureRuleExecutionPreparationResult(MailFutureRuleExecutionPreparationDisposition.Unavailable));
        return Task.Run(()=>ReadFutureRulePreparationOwnedAsync(request,document,account,token),token);
    }

    public Task<MailFutureRuleExecutionResult> ExecuteFutureRuleAsync(string executionId,
        MailFutureRuleExecutionReadRequest request, IRetainedMailRuleDocumentAdmission document,
        IQueueCreationIdentityAdmission account, CancellationToken token)
    {
        if(!MailFutureRoutingLedgerStorageFormat.Identity(executionId))
            throw new ArgumentException("Choose the exact immutable original execution ID.",nameof(executionId));
        ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(document);ArgumentNullException.ThrowIfNull(account);
        return Task.Run(()=>ExecuteFutureRuleOwnedAsync(executionId,request,document,account,token),token);
    }

    private async Task<MailFutureRuleExecutionResult> ExecuteFutureRuleOwnedAsync(string executionId,
        MailFutureRuleExecutionReadRequest request,IRetainedMailRuleDocumentAdmission document,IQueueCreationIdentityAdmission account,
        CancellationToken token)
    {
        IRetainedMailRuleDocumentOperation? retainedFile=null;IDisposable? retainedAccount=null;
        Exception? first=null;MailFutureRuleExecutionResult? result=null;
        try
        {
            retainedFile=RetainRuleDocumentOperation(document);
            retainedAccount=RequireFutureRoutingIssuer().RetainOperation(account,account.Identity.AccountId);
            result=await ExecuteFutureRuleCoreAsync(executionId,request,document,account,token).ConfigureAwait(false);
        }
        catch(Exception error){first=error;}
        finally
        {
            try{retainedAccount?.Dispose();}catch(Exception error){first=first is null?error:new AggregateException(first,error);}
            try{retainedFile?.Dispose();}catch(Exception error){first=first is null?error:new AggregateException(first,error);}
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        return result??throw new InvalidOperationException("The original matching operation returned no result.");
    }

    private async Task<MailFutureOriginalLocator> LocateFutureOriginalWithDataOwnerAsync(IRuleOriginalContinuityStoreIssuer issuer,
        string activation,uint uid,CancellationToken token)
    {
        var lifecycle=await AcquireOperationLeaseAsync(token).ConfigureAwait(false);
        await using var physical=RetainProfileSqlResource(lifecycle);
        using var execution=physical.EnterLifecycleExecution();
        try{return await issuer.LocateFutureOriginalAsync(activation,uid,token).ConfigureAwait(false);}
        catch(Exception error){physical.RecordBodyFailure(error);ProfileMutationDomain.RecordCurrentBodyFailure(error);throw;}
    }

    private async Task<MailFutureRuleExecutionResult> ExecuteFutureRuleCoreAsync(string executionId,
        MailFutureRuleExecutionReadRequest request,IRetainedMailRuleDocumentAdmission document,
        IQueueCreationIdentityAdmission account,CancellationToken token)
    {
        var observer=Volatile.Read(ref futureExecutionSecurityObserver);
        var continuity=Volatile.Read(ref boundRuleOriginalContinuityIssuer);
        if(observer is null || continuity is null)
            return new(executionId,MailFutureRuleExecutionDisposition.NotEntered,
                PreparationHold:MailFutureRuleExecutionPreparationDisposition.Unavailable);
        // Authenticate restart custody before any current-source refusal can
        // conceal an older Prepared/reserved original for this SAME positive UID.
        var locator=await LocateFutureOriginalWithDataOwnerAsync(continuity,request.ActivationId,request.ObservedUid,token).ConfigureAwait(false);
        if(locator.Disposition==MailFutureOriginalLocatorDisposition.ExistingOriginal && locator.ExecutionId is { } originalId)
            return new(originalId,MailFutureRuleExecutionDisposition.ExistingOriginal);
        if(locator.Disposition==MailFutureOriginalLocatorDisposition.UnfinishedOriginalHeld)
            return new(executionId,MailFutureRuleExecutionDisposition.OriginalHeld);
        if(locator.Disposition!=MailFutureOriginalLocatorDisposition.NoMatchingOriginal)
            return new(executionId,MailFutureRuleExecutionDisposition.NotEntered,
                PreparationHold:MailFutureRuleExecutionPreparationDisposition.Unavailable);
        // The preparatory SQL Task includes connection/command/reader/transaction
        // retirement. It has completely returned BEFORE MIME reenters this store.
        var observed=await ReadFutureRuleExecutionPreparationAsync(request,document,account,token).ConfigureAwait(false);
        if(observed.Disposition==MailFutureRuleExecutionPreparationDisposition.ExistingExecution && observed.ExistingExecutionId is { } existing)
            return new(existing,MailFutureRuleExecutionDisposition.ExistingOriginal);
        if(observed.Disposition!=MailFutureRuleExecutionPreparationDisposition.CompleteDataOnly || observed.Preparation is not { } preparation)
            return new(executionId,MailFutureRuleExecutionDisposition.NotEntered,PreparationHold:observed.Disposition);
        var actualParser=observer.ObserveAsync(this,preparation.Source,preparation.Origin.ContentWitness,
            preparation.Origin.RawPointerWitness,preparation.DatabaseEpoch,token);
        var headers=await actualParser.ConfigureAwait(false);
        if(headers is null || headers.RawSha256!=preparation.Origin.RawMimeSha256)
            return new(executionId,MailFutureRuleExecutionDisposition.NotEntered,
                PreparationHold:MailFutureRuleExecutionPreparationDisposition.UnknownSource);
        var protectionBudget=new FutureRoutingOutputAdmission();
        var characters=checked((long)preparation.Summary.From.Length+preparation.Summary.Subject.Length+
            preparation.Summary.BodyPreview.Length+headers.ListId.Length+headers.ListUnsubscribe.Length+516);
        protectionBudget.Charge(checked(8*characters+8192),checked(4*characters+4096));
        if(OriginalCleaningProtectionPolicy.RiskFlags(preparation.Summary,headers).Count!=0)
            return new(executionId,MailFutureRuleExecutionDisposition.NotEntered,
                PreparationHold:MailFutureRuleExecutionPreparationDisposition.Protected);
        // This private context comes only from our OWN completed parser Task and
        // exact same-store source; no caller-shaped approval/phase is accepted.
        var purpose=new FutureRuleExecutionContext(preparation,headers);
        var plans=Array.AsReadOnly(new[]{new RuleApplyMessagePlan(preparation.Summary,
            preparation.SourceFolder,MailProviderKind.ImapSmtp,
            Array.AsReadOnly(new[]{new RuleApplyActionProposal(preparation.RuleId,preparation.RuleName,
                preparation.RuleOrder,RuleApplyActionKind.MoveToFolder,preparation.DestinationFolder.Id,
                preparation.DestinationFolder.Name,preparation.DestinationFolder.ProviderPath,
                preparation.DestinationFolder.Kind)}),preparation.Account)});
        RuleOriginalEncodedRoster roster;
        try
        {
            roster=RuleOriginalExecutionCodec.EncodeFutureRoster(preparation.DocumentGeneration,
                preparation.DocumentFingerprint,preparation.Source.AccountIncarnationId,plans,preparation.Origin);
        }
        catch(InvalidDataException)
        {
            // Only this pure closed canonical encoder is being interpreted.
            // Unsupported representation is a pre-native hold, not a claim
            // about provider failures, physical retirement or actual heap fit.
            return new(executionId,MailFutureRuleExecutionDisposition.NotEntered,
                PreparationHold:MailFutureRuleExecutionPreparationDisposition.RepresentationHeld);
        }
        var identity=await ObserveEstablishedOriginalRuleJournalIdentityAsync(
            new(continuity.Binding.ProfileFingerprint),token).ConfigureAwait(false);
        if(identity.Disposition!=RuleOriginalJournalIdentityDisposition.Observed ||
            identity.DatabaseEpoch!=preparation.DatabaseEpoch || identity.JournalHeadRevision is not { } head)
            return new(executionId,MailFutureRuleExecutionDisposition.NotEntered,
                PreparationHold:MailFutureRuleExecutionPreparationDisposition.Unavailable);
        var requestHash=FutureRuleRequestFingerprint(executionId,continuity.Binding.ProfileFingerprint,
            preparation.DatabaseEpoch,roster.Sha256,head);
        var apply=new RuleOriginalApplyRequest(executionId,continuity.Binding.ProfileFingerprint,requestHash,
            preparation.DocumentGeneration,preparation.DocumentFingerprint,preparation.Source.AccountIncarnationId,
            roster.Sha256,preparation.DatabaseEpoch,head,plans)
            {FutureOrigin=preparation.Origin,CompletePreviewGroupCount=1};
        var local=await ApplyOriginalMailRuleExecutionCoreAsync(document,apply,account,purpose,token).ConfigureAwait(false);
        return new(executionId,local.Disposition==RuleOriginalApplyDisposition.AcknowledgedLocal
            ? MailFutureRuleExecutionDisposition.OriginalAcknowledgedLocal:MailFutureRuleExecutionDisposition.OriginalHeld,local);
    }

    private sealed class FutureRuleExecutionContext(MailFutureRuleExecutionPreparation preparation,
        OriginalCleaningProtectionHeaderObservation headers)
    {
        internal readonly MailFutureRuleExecutionPreparation Preparation=preparation;
        internal readonly OriginalCleaningProtectionHeaderObservation Headers=headers;
        internal string? PostQueueContentWitness;
    }

    private static string FutureRuleRequestFingerprint(string executionId,string profile,string epoch,string roster,long head)
    {
        // All fields are bounded canonical IDs/hashes; no arbitrary text factory.
        var text="Tapal.FutureRuleExecution.v4\0"+executionId+profile+epoch+roster+
            head.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private async Task<MailFutureRuleExecutionPreparationResult> ReadFutureRulePreparationOwnedAsync(
        MailFutureRuleExecutionReadRequest request,IRetainedMailRuleDocumentAdmission admission,
        IQueueCreationIdentityAdmission account,CancellationToken token)
    {
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        IRetainedMailRuleDocumentOperation? document=null;IDisposable? retainedAccount=null;
        Exception? first=null;MailFutureRuleExecutionPreparationResult? result=null;
        try
        {
            document=RetainRuleDocumentOperation(admission);
            if(document.Generation!=request.ExpectedDocumentGeneration || document.Fingerprint!=request.ExpectedDocumentFingerprint)
                result=new(MailFutureRuleExecutionPreparationDisposition.Changed);
            else
            {
                retainedAccount=RequireFutureRoutingIssuer().RetainOperation(account,account.Identity.AccountId);
                result=await RunFutureRoutingTransactionAsync(false,(connection,transaction,epoch,cancellation)=>
                    ReadFutureRulePreparationInSnapshotAsync(connection,transaction,epoch,request,document,
                        account.Identity,output,cancellation),request.ActivationId,token).ConfigureAwait(false);
            }
        }
        catch(Exception error){first=error;}
        finally
        {
            try{retainedAccount?.Dispose();}catch(Exception error){first=first is null?error:new AggregateException(first,error);}
            try{document?.Dispose();}catch(Exception error){first=first is null?error:new AggregateException(first,error);}
        }
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        return result??throw new InvalidOperationException("The original matching source returned no observation.");
    }

    private async Task<MailFutureRuleExecutionPreparationResult> ReadFutureRulePreparationInSnapshotAsync(
        SqliteConnection connection,SqliteTransaction transaction,string epoch,MailFutureRuleExecutionReadRequest request,
        IRetainedMailRuleDocumentOperation document,QueueCreationIdentity identity,FutureRoutingOutputAdmission output,
        CancellationToken token,string? linkedExecutionId=null)
    {
        MailFutureRuleExecutionPreparationResult Held(MailFutureRuleExecutionPreparationDisposition why)=>new(why);
        var activation=await ReadFutureActivationAsync(connection,transaction,request.ActivationId,output,token).ConfigureAwait(false);
        if(activation is null || activation.Phase!=MailFutureRoutingPhase.Active || epoch!=request.ExpectedDatabaseEpoch ||
            activation.SourceDatabaseEpoch!=epoch || activation.Revision!=request.ExpectedActivationRevision ||
            !FutureIdentityMatches(activation,identity) || !FutureDefinitionMatches(document,activation) ||
            !await MatchesFutureRoutingCurrentScopeAsync(connection,transaction,activation.Scope,identity,token).ConfigureAwait(false))
            return Held(MailFutureRuleExecutionPreparationDisposition.Changed);
        var rows=await ReadFutureWorkRowsAsync(connection,transaction,
            "WHERE activation_id=$id COLLATE BINARY AND observed_uid=$uid LIMIT 2;",2,output,token,
            ("$id",activation.Id),("$uid",(long)request.ObservedUid)).ConfigureAwait(false);
        if(rows.Count!=1)return Held(MailFutureRuleExecutionPreparationDisposition.Changed);
        var work=rows[0];
        if(work.ExecutionId is not null && work.ExecutionId!=linkedExecutionId)
            return new(MailFutureRuleExecutionPreparationDisposition.ExistingExecution,ExistingExecutionId:work.ExecutionId);
        if((linkedExecutionId is null
                ? work.Revision!=request.ExpectedWorkRevision || work.State is not (MailFutureRoutingWorkState.PendingProof or MailFutureRoutingWorkState.SourceHeld)
                : work.Revision!=checked(request.ExpectedWorkRevision+1) || work.State!=MailFutureRoutingWorkState.ExecutionLinked || work.ExecutionId!=linkedExecutionId) ||
            work.ObservedUid<activation.ActivationUidnextFloor || work.ObservedUid>activation.ScannedThroughUid)
            return Held(MailFutureRuleExecutionPreparationDisposition.Changed);
        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        var message=work.SourceMessageId;
        if(message is null)
        {
            var aliases=await ReadLocalProfileRowsAsync(connection,transaction,"""
                SELECT typeof(message_id),length(CAST(message_id AS BLOB)),CAST(message_id AS BLOB)
                FROM provider_message_aliases WHERE account_id=$account COLLATE BINARY AND folder_provider_path=$path COLLATE BINARY
                    AND provider_message_id=$uid COLLATE BINARY AND uid_validity=$epoch LIMIT 2;
                """,r=>FutureRoutingStoredText(r,0,1000,false,encoding,output)!,2,token,
                [("$account",activation.Scope.AccountId),("$path",activation.Scope.SourceFolderProviderPath),
                    ("$uid",work.ObservedUid.ToString(System.Globalization.CultureInfo.InvariantCulture)),("$epoch",(long)activation.SourceUidValidity)]).ConfigureAwait(false);
            if(aliases.Count>1)throw InvalidFutureRoutingRow();
            if(aliases.Count==0)return Held(MailFutureRuleExecutionPreparationDisposition.UnknownSource);
            message=aliases[0];
        }
        var local=new FutureRoutingInputAdmission(activation.Scope.AccountIncarnationId,encoding);
        if(!local.StartUid())return Held(MailFutureRuleExecutionPreparationDisposition.CapacityHeld);
        var location=await local.ReadLocationAsync(connection,transaction,activation.Scope.AccountId,message,token).ConfigureAwait(false);
        if(!location.Admitted || location.Value is not {PendingOperationId:null,PendingDestinationPath:null} current ||
            current.Location.FolderProviderPath!=activation.Scope.SourceFolderProviderPath ||
            current.Location.UidValidity!=activation.SourceUidValidity || current.Location.ProviderMessageId!=
                work.ObservedUid.ToString(System.Globalization.CultureInfo.InvariantCulture))
            return Held(MailFutureRuleExecutionPreparationDisposition.UnknownSource);
        var content=new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default);
        var proof=await ReadFutureSourceProofAsync(connection,transaction,activation.Scope,message,work.SourceMessageIncarnation,
            content,output,token).ConfigureAwait(false);
        if(proof is null || !ObservedMailingListIdentity.Comparer.Equals(proof.Value.ListId,activation.Scope.ObservedListId))
            return Held(MailFutureRuleExecutionPreparationDisposition.UnknownSource);
        var folders=await ReadFutureExecutionFoldersAsync(connection,transaction,activation.Scope,encoding,output,token).ConfigureAwait(false);
        if(folders.Count!=2)return Held(MailFutureRuleExecutionPreparationDisposition.Changed);
        var rule=document.Rules.Single(value=>value.Id==activation.RuleId);
        var origin=new RuleOriginalFutureOrigin(activation.Id,activation.Revision,work.ObservedUid,request.ExpectedWorkRevision,
            work.OriginalPageId,work.OriginalPageRevision,activation.SourceUidValidity,activation.ActivationUidnextFloor,
            activation.Scope,activation.RuleFingerprint,rule.StopProcessing,proof.Value.Content,proof.Value.Pointer,
            proof.Value.Raw,proof.Value.ListId);
        return new(MailFutureRuleExecutionPreparationDisposition.CompleteDataOnly,new(origin,epoch,proof.Value.Source,
            proof.Value.Summary,folders.Single(value=>value.Id==activation.Scope.SourceFolderId),
            folders.Single(value=>value.Id==activation.Scope.DestinationFolderId),identity,rule.Id,rule.Name,rule.Order,
            document.Generation,document.Fingerprint));
    }

    private static async Task<IReadOnlyList<MailFolder>> ReadFutureExecutionFoldersAsync(SqliteConnection connection,
        SqliteTransaction transaction,MailFutureListRoutingScope scope,ProfileLogicalSqlTextEncoding encoding,
        FutureRoutingOutputAdmission output,CancellationToken token)
    {
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT typeof(id),length(CAST(id AS BLOB)),CAST(id AS BLOB),
                typeof(account_id),length(CAST(account_id AS BLOB)),CAST(account_id AS BLOB),
                typeof(name),length(CAST(name AS BLOB)),CAST(name AS BLOB),
                typeof(kind),length(CAST(kind AS BLOB)),CAST(kind AS BLOB),
                typeof(provider_path),length(CAST(provider_path AS BLOB)),CAST(provider_path AS BLOB),
                typeof(total_count),total_count,typeof(unread_count),unread_count
            FROM folders WHERE account_id=$account COLLATE BINARY AND
                (id=$source COLLATE BINARY OR id=$destination COLLATE BINARY) ORDER BY id COLLATE BINARY LIMIT 3;
            """,reader=>
            {
                var id=FutureRoutingStoredText(reader,0,4096,false,encoding,output)!;
                var account=FutureRoutingStoredText(reader,3,4096,false,encoding,output)!;
                var name=FutureRoutingStoredText(reader,6,OriginalCleaningDurableFormat.MaximumLabelCharacters,false,encoding,output,true)!;
                var kindText=FutureRoutingStoredText(reader,9,128,false,encoding,output)!;
                var path=FutureRoutingStoredText(reader,12,4096,true,encoding,output);
                if(!Enum.TryParse<WellKnownFolder>(kindText,out var kind) || !Enum.IsDefined(kind))throw InvalidFutureRoutingRow();
                var total=FutureRoutingStoredInteger(reader,15,0,long.MaxValue,false)!.Value;
                var unread=FutureRoutingStoredInteger(reader,17,0,total,false)!.Value;
                return new MailFolder(id,account,name,kind,path,total,unread);
            },3,token,[("$account",scope.AccountId),("$source",scope.SourceFolderId),("$destination",scope.DestinationFolderId)]).ConfigureAwait(false);
        if(rows.Count!=2 || rows.Any(value=>value.AccountId!=scope.AccountId) ||
            rows.Count(value=>value.Id==scope.SourceFolderId && value.ProviderPath==scope.SourceFolderProviderPath)!=1 ||
            rows.Count(value=>value.Id==scope.DestinationFolderId && value.ProviderPath==scope.DestinationFolderProviderPath)!=1)
            return Array.Empty<MailFolder>();
        return rows;
    }
    private static MailFutureRuleExecutionReadRequest FutureReadRequest(MailFutureRuleExecutionPreparation value) =>
        new(value.Origin.ActivationId,value.Origin.ObservedUid,value.Origin.ActivationRevision,value.Origin.WorkRevision,
            value.DatabaseEpoch,value.DocumentGeneration,value.DocumentFingerprint);

    private async Task<MailFutureRuleExecutionPreparation?> ValidateFutureExecutionBeforeEffectAsync(SqliteConnection connection,
        SqliteTransaction transaction,IRetainedMailRuleDocumentOperation document,IQueueCreationIdentityAdmission account,
        string executionId,FutureRuleExecutionContext context,CancellationToken token)
    {
        var budget=new FutureRoutingOutputAdmission();budget.Charge(1_000_000,500_000);
        var epoch=await ScalarAsync<string>(connection,
            "SELECT database_epoch FROM rule_original_journal_identity WHERE singleton=1;",token,transaction).ConfigureAwait(false);
        if(epoch!=context.Preparation.DatabaseEpoch)return null;
        var read=await ReadFutureRulePreparationInSnapshotAsync(connection,transaction,epoch,
            FutureReadRequest(context.Preparation),document,account.Identity,budget,token,executionId).ConfigureAwait(false);
        if(read.Preparation is not { } fresh || fresh.Origin!=context.Preparation.Origin ||
            !SameRuleMatchSource(context.Preparation.Summary,fresh.Summary) ||
            fresh.Source!=context.Preparation.Source || context.Headers.RawSha256!=fresh.Origin.RawMimeSha256)
            return null;
        var text=checked((long)fresh.Summary.From.Length+fresh.Summary.Subject.Length+fresh.Summary.BodyPreview.Length+
            context.Headers.ListId.Length+context.Headers.ListUnsubscribe.Length+516);
        budget.Charge(checked(8*text+8192),checked(4*text+4096));
        return OriginalCleaningProtectionPolicy.RiskFlags(fresh.Summary,context.Headers).Count==0 ? fresh:null;
    }

    private async Task LinkFutureWorkToOriginalAsync(SqliteConnection connection,SqliteTransaction transaction,
        IRetainedMailRuleDocumentOperation document,IQueueCreationIdentityAdmission account,RuleOriginalApplyRequest request,
        FutureRuleExecutionContext context,CancellationToken token)
    {
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        var fresh=await ReadFutureRulePreparationInSnapshotAsync(connection,transaction,request.ExpectedDatabaseEpoch,
            FutureReadRequest(context.Preparation),document,account.Identity,output,token).ConfigureAwait(false);
        if(fresh.Preparation is not { } value || value.Origin!=context.Preparation.Origin ||
            value.Source!=context.Preparation.Source || !SameRuleMatchSource(value.Summary,context.Preparation.Summary) ||
            context.Headers.RawSha256!=value.Origin.RawMimeSha256)
            throw new InvalidOperationException("The exact matching work changed before original reservation.");
        var origin=value.Origin;
        await WriteLocalProfileRowAsync(connection,transaction,"""
            UPDATE rule_future_arrivals SET revision=revision+1,original_revision=revision+1,state=3,original_state=3,
                source_message_id=$message,source_message_incarnation=$incarnation,content_witness=$content,
                raw_pointer_witness=$pointer,raw_mime_sha256=$raw,observed_list_id=$list,execution_id=$execution,
                hold_reason=0,updated_at=$now
            WHERE activation_id=$activation COLLATE BINARY AND observed_uid=$uid AND revision=$revision
                AND state IN(0,1) AND execution_id IS NULL;
            ""","The exact future UID already has an original or changed before reservation.",token,
            ("$message",value.Source.MessageId),("$incarnation",value.Source.MessageLocalIncarnationToken),
            ("$content",origin.ContentWitness),("$pointer",origin.RawPointerWitness),("$raw",origin.RawMimeSha256),
            ("$list",origin.ObservedListId),("$execution",request.ExecutionId),("$now",FormatInstant(DateTimeOffset.UtcNow)),
            ("$activation",origin.ActivationId),("$uid",(long)origin.ObservedUid),("$revision",origin.WorkRevision)).ConfigureAwait(false);
    }

    private async Task<bool> CaptureFuturePostQueueWitnessAsync(SqliteConnection connection,SqliteTransaction transaction,
        FutureRuleExecutionContext context,CancellationToken token)
    {
        var p=context.Preparation;var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        var content=new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default);
        var current=await ReadFutureSourceProofAsync(connection,transaction,p.Origin.Scope,p.Source.MessageId,
            p.Source.MessageLocalIncarnationToken,content,output,token,p.Origin.Scope.DestinationFolderId).ConfigureAwait(false);
        if(current is null || current.Value.Source!=p.Source || current.Value.Raw!=p.Origin.RawMimeSha256 ||
            current.Value.Pointer!=p.Origin.RawPointerWitness || current.Value.Summary.IsRead!=p.Summary.IsRead ||
            current.Value.Summary.IsFlagged!=p.Summary.IsFlagged ||
            !ObservedMailingListIdentity.Comparer.Equals(current.Value.ListId,p.Origin.Scope.ObservedListId))return false;
        context.PostQueueContentWitness=current.Value.Content;
        return true;
    }

    // DATA retained by the actual original claimed flight. It is not a live
    // native lease/certificate. Every history/SQL/raw producer is joined and
    // physically retired before the next reentrant callback begins.
    private sealed class FutureReplayEvidence
    {
        internal RuleOriginalHistoryEntry? Original;
        internal MailFutureRuleReplayPreparation? Preparation;
        internal OriginalCleaningProtectionHeaderObservation? Headers;
    }

    private async Task<RuleOriginalHistoryEntry> ReadExactFutureOriginalHistoryAsync(CompletionFlight owner,CancellationToken token)
    {
        // SAME original configured native/history API, not a supplied listing.
        // Its full Task includes all native, reader, SQL and lifecycle retirement.
        var actualProducer=ListOriginalMailRuleHistoryAsync(token);
        var actual=await actualProducer.ConfigureAwait(false);
        if(!actual.ContinuityVerified || !actual.CompleteLocalListing || actual.Failure is not null ||
            owner.FutureExecutionId is null)throw CompletionHeld();
        var exact=actual.Originals.Where(value=>value.ExecutionId==owner.FutureExecutionId).Take(2).ToArray();
        if(exact.Length!=1 || exact[0].RosterFormatVersion!=4 ||
            exact[0].Disposition!=RuleOriginalExecutionObservationDisposition.OriginalAcknowledgedLocal ||
            exact[0].EffectFacts?.FutureOrigin is null)throw CompletionHeld();
        return exact[0]; // Purpose-needed one-row DATA, no full history kept across provider work.
    }

    private async Task PrepareFutureClaimedProviderAsync(CompletionFlight owner,CancellationToken token)
    {
        RequireCompletionOrigin(owner);
        if(owner.FutureExecutionId is null || owner.FutureDocumentOperation is null ||
            owner.Claim is not {RulesOriginFormat:4,Kind:MessageOperationKind.Move} claim ||
            claim.Id!="rules-"+owner.FutureExecutionId+"-000-0000" ||
            owner.AccountOwner is not IQueueCreationIdentityAdmission ||
            Volatile.Read(ref boundRuleOriginalContinuityIssuer) is not IRuleOriginalHistoryReviewIssuer ||
            Volatile.Read(ref futureExecutionSecurityObserver) is not { } observer)throw CompletionHeld();
        var evidence=new FutureReplayEvidence();owner.FutureEvidence=evidence;
        var original=await ReadExactFutureOriginalHistoryAsync(owner,token).ConfigureAwait(false);
        var facts=original.EffectFacts!;
        if(facts.Groups.Count!=1 || facts.Receipts.Count!=1 || facts.Receipts[0].Actions.Count!=1 ||
            facts.Receipts[0].Actions[0].OperationId!=claim.Id || facts.Receipts[0].Actions[0].OperationKind!=claim.Kind ||
            facts.Receipts[0].FuturePostQueueContentWitness is not { } postContent)throw CompletionHeld();
        evidence.Original=original;
        MailFutureRuleReplayPreparation? before=null;
        await RunCompletionPhysicalAsync(owner,async (connection,transaction)=>
        {
            before=await ReadFutureClaimedSourceAsync(connection,transaction,owner,facts,postContent,token).ConfigureAwait(false);
            return true;
        },_=>{}).ConfigureAwait(false);
        if(before is null)throw CompletionHeld();
        evidence.Preparation=before;
        // ALL actual preparatory SQL/native readers, commands, connections and
        // lifecycle descriptors have returned through their original finally.
        var actualParser=observer.ObserveAsync(this,before.Source,before.ContentWitness,before.RawPointerWitness,before.DatabaseEpoch,token);
        var headers=await actualParser.ConfigureAwait(false);
        if(headers is null || headers.RawSha256!=before.RawMimeSha256)throw CompletionHeld();
        evidence.Headers=headers;
        var budget=new FutureRoutingOutputAdmission();
        var chars=checked((long)before.Summary.From.Length+before.Summary.Subject.Length+before.Summary.BodyPreview.Length+
            headers.ListId.Length+headers.ListUnsubscribe.Length+516);
        budget.Charge(checked(8*chars+8192),checked(4*chars+4096));
        if(OriginalCleaningProtectionPolicy.RiskFlags(before.Summary,headers).Count!=0)throw CompletionHeld();
        var fresh=await ReadExactFutureOriginalHistoryAsync(owner,token).ConfigureAwait(false);
        if(fresh.RequestFingerprint!=original.RequestFingerprint || fresh.RosterSha256!=original.RosterSha256 ||
            fresh.DatabaseEpoch!=original.DatabaseEpoch || fresh.EffectFacts!.RosterSha256!=facts.RosterSha256 ||
            fresh.EffectFacts.Receipts[0].FuturePostQueueContentWitness!=postContent)throw CompletionHeld();
        await RunCompletionPhysicalAsync(owner,async (connection,transaction)=>
        {
            if(!await RequireExactCompletionClaimAsync(connection,transaction,owner,false).ConfigureAwait(false))throw CompletionHeld();
            var current=await ReadFutureClaimedSourceAsync(connection,transaction,owner,facts,postContent,token).ConfigureAwait(false);
            if(current is null || current.Source!=before.Source || current.ContentWitness!=before.ContentWitness ||
                current.RawPointerWitness!=before.RawPointerWitness || current.RawMimeSha256!=headers.RawSha256 ||
                !SameRuleMatchSource(before.Summary,current.Summary))throw CompletionHeld();
            var journal=await ReadOriginalJournalIdentityAsync(connection,transaction,token).ConfigureAwait(false);
            if(journal.Epoch!=fresh.DatabaseEpoch || journal.Head!=fresh.EffectFacts.JournalHeadRevision)throw CompletionHeld();
            return true;
        },_=>{}).ConfigureAwait(false);
        // Provider permission remains the genuine original claim/live account,
        // unchanged retained rules-file operation and final same-store predicate.
        // A historical DTO/hash or the CLOSED native lease never substitutes.
    }

    private async Task<MailFutureRuleReplayPreparation?> ReadFutureClaimedSourceAsync(SqliteConnection connection,
        SqliteTransaction transaction,CompletionFlight owner,RuleOriginalHistoricalFacts facts,string postContent,CancellationToken token)
    {
        var origin=facts.FutureOrigin!;var account=((IQueueCreationIdentityAdmission)owner.AccountOwner).Identity;
        var document=owner.FutureDocumentOperation??throw CompletionHeld();var claim=owner.Claim!;
        var output=new FutureRoutingOutputAdmission();output.Charge(1_000_000,500_000);
        var epoch=await ScalarAsync<string>(connection,"SELECT database_epoch FROM rule_original_journal_identity WHERE singleton=1;",token,transaction).ConfigureAwait(false);
        var activation=await ReadFutureActivationAsync(connection,transaction,origin.ActivationId,output,token).ConfigureAwait(false);
        if(epoch!=facts.DatabaseEpoch || activation is null || activation.Phase!=MailFutureRoutingPhase.Active ||
            activation.SourceDatabaseEpoch!=epoch || activation.Scope!=origin.Scope || activation.RuleFingerprint!=origin.OperationalFingerprint ||
            activation.SourceUidValidity!=origin.SourceUidValidity || !FutureIdentityMatches(activation,account) ||
            !FutureDefinitionMatches(document,activation) || document.Generation!=facts.RosterIdentity.DocumentGeneration ||
            document.Fingerprint!=facts.RosterIdentity.DocumentFingerprint || claim.CreationIdentity!=facts.Groups[0].CreationIdentity ||
            !await MatchesFutureRoutingCurrentScopeAsync(connection,transaction,origin.Scope,account,token).ConfigureAwait(false))return null;
        var work=await ReadFutureWorkRowsAsync(connection,transaction,
            "WHERE activation_id=$activation COLLATE BINARY AND observed_uid=$uid LIMIT 2;",2,output,token,
            ("$activation",origin.ActivationId),("$uid",(long)origin.ObservedUid)).ConfigureAwait(false);
        if(work.Count!=1 || work[0].State!=MailFutureRoutingWorkState.ExecutionLinked || work[0].ExecutionId!=owner.FutureExecutionId ||
            work[0].SourceMessageId!=claim.MessageId || work[0].ContentWitness!=origin.ContentWitness ||
            work[0].RawPointerWitness!=origin.RawPointerWitness || work[0].RawMimeSha256!=origin.RawMimeSha256 ||
            work[0].OriginalPageId!=origin.OriginalPageId || work[0].OriginalPageRevision!=origin.OriginalPageRevision)return null;
        var encoding=await ReadFutureRoutingEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        var folders=await ReadFutureExecutionFoldersAsync(connection,transaction,origin.Scope,encoding,output,token).ConfigureAwait(false);
        if(folders.Count!=2)return null;
        var source=new SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits.Default);
        var proof=await ReadFutureSourceProofAsync(connection,transaction,origin.Scope,claim.MessageId!,
            facts.Groups[0].MessageLocalIncarnationToken,source,output,token,origin.Scope.DestinationFolderId).ConfigureAwait(false);
        if(proof is null || proof.Value.Content!=postContent || proof.Value.Pointer!=origin.RawPointerWitness ||
            proof.Value.Raw!=origin.RawMimeSha256 || proof.Value.Summary.IsRead!=facts.Groups[0].Message.IsRead ||
            proof.Value.Summary.IsFlagged!=facts.Groups[0].Message.IsFlagged ||
            !ObservedMailingListIdentity.Comparer.Equals(proof.Value.ListId,origin.Scope.ObservedListId))return null;
        var payload=ProviderNeutralMailOperationPayloads.Deserialize<MoveMailOperation>(claim);
        if(payload.DestinationFolderProviderPath!=origin.Scope.DestinationFolderProviderPath ||
            payload.Message.FolderProviderPath!=origin.Scope.SourceFolderProviderPath ||
            payload.Message.UidValidity!=origin.SourceUidValidity ||
            payload.Message.ProviderMessageId!=origin.ObservedUid.ToString(System.Globalization.CultureInfo.InvariantCulture))return null;
        var input=new FutureRoutingInputAdmission(origin.Scope.AccountIncarnationId,encoding);
        if(!input.StartUid())return null;
        var location=await input.ReadLocationAsync(connection,transaction,origin.Scope.AccountId,claim.MessageId!,token).ConfigureAwait(false);
        if(!location.Admitted || location.Value is not {PendingOperationId:null,PendingDestinationPath:null} current ||
            current.Location!=payload.Message)return null;
        return new(owner.FutureExecutionId!,claim.Id,origin,proof.Value.Source,epoch,postContent,origin.RawPointerWitness,
            origin.RawMimeSha256,proof.Value.Summary);
    }

    private async Task SetFutureClaimedTerminalAsync(SqliteConnection connection,SqliteTransaction transaction,
        CompletionFlight owner,string disposition)
    {
        if(owner.Claim?.RulesOriginFormat!=4)return;
        // Provider ACK/MoveResponse was required by the original command owner.
        // Local queue acknowledgement never enters this provider terminal hook.
        if(disposition is "move" or "completed")
        {
            if(owner.FutureEvidence?.Preparation is not { } p || owner.FutureEvidence.Headers is null ||
                !owner.ProviderStarted || owner.FutureDocumentOperation is null)throw CompletionHeld();
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE rule_future_arrivals SET state=4,original_state=4,revision=revision+1,original_revision=revision+1,updated_at=$now
                WHERE activation_id=$activation COLLATE BINARY AND observed_uid=$uid AND state=3 AND execution_id=$execution COLLATE BINARY;
                ""","Actual future provider completion lost its exact original link.",CancellationToken.None,
                ("$activation",p.Origin.ActivationId),("$uid",(long)p.Origin.ObservedUid),("$execution",owner.FutureExecutionId),
                ("$now",FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
        }
        else if(disposition is "review_required" or "conflict" or "abort")
        {
            // Missing/malformed origin still leaves durable queue4 held. No
            // match is not Clear, a legacy fallback or an execution permission.
            await ExecuteNonQueryAsync(connection,"""
                UPDATE rule_future_arrivals SET state=5,original_state=5,revision=revision+1,original_revision=revision+1,updated_at=$now
                WHERE execution_id=$execution COLLATE BINARY AND state=3;
                """,CancellationToken.None,transaction,("$execution",owner.FutureExecutionId),("$now",FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
        }
    }

    private static async Task RequireFuture119MigrationDependenciesAsync(SqliteConnection connection,
        SqliteTransaction transaction,CancellationToken cancellationToken)
    {
                                if(await ScalarAsync<long>(connection,"PRAGMA foreign_keys;",cancellationToken,transaction)!=1 ||
                                    await ScalarAsync<long>(connection,"""
                                        SELECT EXISTS(SELECT 1 FROM sqlite_master child,pragma_foreign_key_list(child.name) fk
                                            WHERE child.type='table' AND fk."table" COLLATE NOCASE IN('restore_import_items_v10','restore_import_quarantine_items_v10',
                                                'restore_import_item_observations_v10','restore_import_typed_identity_maps_v10')
                                            AND child.name COLLATE NOCASE NOT IN('restore_import_items_v10','restore_import_quarantine_items_v10',
                                                'restore_import_item_observations_v10','restore_import_typed_identity_maps_v10')) OR
                                            EXISTS(SELECT 1 FROM sqlite_master WHERE tbl_name COLLATE NOCASE IN('restore_import_items_v10','restore_import_quarantine_items_v10',
                                                'restore_import_item_observations_v10','restore_import_typed_identity_maps_v10')
                                                AND type!='table' AND sql IS NOT NULL);
                                        """,cancellationToken,transaction)!=0)throw SelectedMigrationHeld();
    }

}
