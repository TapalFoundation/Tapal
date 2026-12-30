// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Mail;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private readonly object originalMailAssetRestoreIssuer=new();
    internal sealed class OriginalMailAssetRestoreTransaction : IDisposable
    {
        private readonly SqliteLocalMailStore store;
        private readonly SqliteConnection connection;
        private readonly RestoreAttemptWrite attempt;
        private readonly RuleProfileRootIoAdmission root;
        private ProfilePhysicalResourceLoan? loan;
        private readonly Action requireTarget;
        private readonly SupportedRestoreMailAssetIntent intent;
        private readonly bool[] coreMessages;
        private SqliteTransaction? transaction;
        private SupportedRestoreMailAssetOutcomeResource? resource;
        private int active=1,liveFact;
        private bool rollbackUnconfirmed;
        private OriginalMailAssetRestoreTransaction(SqliteLocalMailStore store,SqliteConnection connection,
            RestoreAttemptWrite attempt,Action requireTarget,SupportedRestoreMailAssetIntent intent)
        {
            this.store=store;this.connection=connection;this.attempt=attempt;this.requireTarget=requireTarget;this.intent=intent;
            root=RuleProfileRootIoAdmission.Current??throw InvalidPeerRestore();
            coreMessages=new bool[intent.TargetRows.Count];
        }
        internal static OriginalMailAssetRestoreTransaction Issue(object privateIssuer,SqliteLocalMailStore store,
            SqliteConnection owned,RestoreAttemptWrite attempt,Action requireTarget,SupportedRestoreMailAssetIntent intent)
        {
            if(!ReferenceEquals(privateIssuer,store.originalMailAssetRestoreIssuer) || !attempt.AdmissionKnown ||
                attempt.TargetEpoch!=intent.Binding.TargetEpoch || attempt.AttemptId!=intent.Binding.MainAttemptId)throw InvalidPeerRestore();
            var port=new OriginalMailAssetRestoreTransaction(store,owned,attempt,requireTarget,intent);
            port.RequireOriginal(false);
            port.resource=attempt.Target.CreateOriginalMailOutcome(port,store,attempt,intent);
            port.root.RetainOriginalMailOutcomeUncertainty(port.resource);return port;
        }
        internal void RequireOriginal(bool requireTransaction=true)
        {
            requireTarget();
            if(Volatile.Read(ref active)!=1 || !ReferenceEquals(RuleProfileRootIoAdmission.Current,root) ||
                loan is not null && !ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources,loan) || connection.State!=System.Data.ConnectionState.Open ||
                !attempt.AdmissionKnown || requireTransaction && (transaction is null || !ReferenceEquals(transaction.Connection,connection)))throw InvalidPeerRestore();
            attempt.Target.RequireOriginalMailOutcome(store,attempt);
        }
        internal void BindActual(SqliteLocalMailStore actualStore,SqliteConnection actual,SqliteTransaction actualTransaction)
        {
            RequireOriginal(false);
            if(!ReferenceEquals(actualStore,store) || !ReferenceEquals(actual,connection) || transaction is not null ||
                !ReferenceEquals(actualTransaction.Connection,connection))throw InvalidPeerRestore();transaction=actualTransaction;
            loan=ProfileMutationDomain.CurrentPhysicalResources??throw InvalidPeerRestore();
            attempt.Target.BindActualPhysical(); resource!.BindActualPhysical(loan);
        }
        internal async Task BeginAsync(string actualEpoch,CancellationToken token)
        {RequireOriginal();if(actualEpoch!=attempt.TargetEpoch || actualEpoch==attempt.SourceEpoch || store.secretStore is null)throw InvalidPeerRestore();
            if(await ReadExactSelectedCatalogAsync(connection,transaction!,token).ConfigureAwait(false)!=117)throw InvalidPeerRestore();
            await RequireExactSelectedOriginalSchemaAsync(connection,transaction!,117,token).ConfigureAwait(false);
            await store.RequireSupportedRestoreAttemptAsync(connection,transaction!,attempt,token).ConfigureAwait(false);
            await resource!.BeginAsync(intent,store.secretStore,token).ConfigureAwait(false);}
        internal void RequirePublishedWriter(int index,SelectedStagingWriter writer)
        {RequireOriginal();attempt.Target.RequireMailOutcomeWriter(index,writer);}
        internal void BindLivePublication(int index,SelectedStagingWriter writer)=>resource!.BindLivePublication(index,writer);
        internal void RequirePublicationPrepared(int index,SelectedStagingWriter writer)=>resource!.RequirePublicationPrepared(index,writer);
        internal Task AcknowledgePublishedAsync(int index,SelectedStagingWriter writer,CancellationToken token)=>
            resource!.AcknowledgePublishedAsync(index,writer,token);
        internal void ObserveCoreMessage(string id,string actualGeneration)
        {
            RequireOriginal();if(!IsValidMessageIncarnation(actualGeneration))throw InvalidPeerRestore();
            for(var i=0;i<intent.TargetRows.Count;i++)if(intent.TargetRows[i].Kind==SupportedRestoreMailAssetTargetKind.Message && intent.TargetRows[i].Id==id)
            {if(coreMessages[i])throw InvalidPeerRestore();coreMessages[i]=true;return;}throw InvalidPeerRestore();
        }
        internal async Task PreparePrecommitAsync(CancellationToken token)
        {
            RequireOriginal();for(var i=0;i<intent.TargetRows.Count;i++)
                if(intent.TargetRows[i].Kind==SupportedRestoreMailAssetTargetKind.Message && !coreMessages[i])throw InvalidPeerRestore();
            var rows=await store.CaptureMailOutcomeRowsAsync(connection,transaction!,intent,token).ConfigureAwait(false);
            await resource!.PreparePrecommitAsync(rows,token).ConfigureAwait(false);
        }
        // These two writes immediately follow the corresponding real ADO return.
        // No guard, callback, allocation or dependent IO intervenes.
        internal void ObserveCommitReturned()=>Volatile.Write(ref liveFact,(int)SupportedRestoreMailAssetMainFact.CommitReturned);
        internal void ObserveRollbackReturned()=>Volatile.Write(ref liveFact,(int)SupportedRestoreMailAssetMainFact.RollbackReturned);
        internal bool WasBoundTo(SqliteTransaction actual)=>ReferenceEquals(transaction,actual);
        internal void ObserveRollbackUnconfirmed()=>Volatile.Write(ref rollbackUnconfirmed,true);
        internal bool RollbackUnconfirmed=>Volatile.Read(ref rollbackUnconfirmed);
        internal SupportedRestoreMailAssetMainFact LiveFact=>(SupportedRestoreMailAssetMainFact)Volatile.Read(ref liveFact);
        internal Task PublishTerminalAsync()=>resource!.PublishTerminalAsync(CancellationToken.None);
        internal SupportedRestoreMailAssetOutcomeObservation? Observation=>resource?.Observation;
        public void Dispose()=>Interlocked.Exchange(ref active,0);
    }
    private OriginalMailAssetRestoreTransaction IssueOriginalMailAssetRestoreTransaction(SqliteConnection owned,
        RestoreAttemptWrite attempt,Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot,RestoredMailRoot> roots,
        Action requireTarget)
    {
        var capacities=MailOutcomeCapacities(attempt.Plan);
        var binding=attempt.Target.CreateOriginalMailOutcomeBinding(this,attempt,capacities.Intent,capacities.Image) with
            {NativeObservationKind=ProfileManagedBlobStagingWrite.SelectedNativeObservationKind};
        var records=new SupportedRestoreMailAssetRecord[attempt.Plan.MailAssets.Count];
        for(var i=0;i<records.Length;i++)
        {
            var r=attempt.Plan.MailAssets[i];var t=r.Target;var slot=attempt.Target.Count+i;
            records[i]=new(i,r.Item,t.ManifestItemId,t.PayloadGroup,t.OperationNamespace,t.RecordOrdinal,(int)t.Root,(int)t.Type,
                (int)t.Disposition,t.Schema,t.PlaintextLength,t.PlaintextSha256,attempt.Target.PublicationToken(slot),
                attempt.Target.PlannedStageKey(slot),attempt.Target.PlannedFinalKey(slot));
        }
        RestoredMailRoot Find(ushort source,string id,SupportedRestoreMailAssetTargetKind kind)
        {
            RestoredMailRoot? found=null;
            foreach(var mapped in roots.Values)if(mapped.Original.Source==source && mapped.Original.Id==id &&
                (kind==SupportedRestoreMailAssetTargetKind.Account?mapped.Original.Account is not null:
                 kind==SupportedRestoreMailAssetTargetKind.Folder?mapped.Original.Folder is not null:mapped.Original.Message is not null))
            {if(found is not null)throw InvalidPeerRestore();found=mapped;}return found??throw InvalidPeerRestore();
        }
        var uses=new SupportedRestoreMailAssetUse[attempt.Plan.MailAssetUses.Count];
        for(var i=0;i<uses.Length;i++)
        {
            var u=attempt.Plan.MailAssetUses[i];var row=u.Row;var sourceMessage=row.Message?.Id??row.Child?.MessageId??throw InvalidPeerRestore();
            var message=Find(row.Source,sourceMessage,SupportedRestoreMailAssetTargetKind.Message);
            var original=message.Original.Message??throw InvalidPeerRestore();
            var account=Find(row.Source,original.AccountId,SupportedRestoreMailAssetTargetKind.Account);
            var folder=Find(row.Source,original.FolderId,SupportedRestoreMailAssetTargetKind.Folder);
            var record=-1;for(var n=0;n<attempt.Plan.MailAssets.Count;n++)if(ReferenceEquals(attempt.Plan.MailAssets[n],u.Record))record=n;
            if(record<0)throw InvalidPeerRestore();
            uses[i]=new(record,row.Source,row.Group,row.Table,row.Known,row.Page,row.Row,row.SourceRowId,row.Schema,u.Field,u.NamespaceOrdinal,
                u.AliasOrdinal,original.AccountId,original.FolderId,original.Id,row.Child?.AttachmentId,account.Id,folder.Id,message.Id,
                row.Child?.AttachmentId is null?null:attempt.Target.PlannedMailAttachmentIdentity(u));
        }
        var rows=new SupportedRestoreMailAssetTargetRow[roots.Count];var next=0;
        foreach(var mapped in roots.Values)
        {
            var r=mapped.Original;var kind=r.Account is not null?SupportedRestoreMailAssetTargetKind.Account:
                r.Folder is not null?SupportedRestoreMailAssetTargetKind.Folder:SupportedRestoreMailAssetTargetKind.Message;
            var parent=r.Folder is { } f?Find(r.Source,f.AccountId,SupportedRestoreMailAssetTargetKind.Account).Id:
                r.Message is { } m?Find(r.Source,m.FolderId,SupportedRestoreMailAssetTargetKind.Folder).Id:null;
            var parts=0;var attachments=0;foreach(var u in uses)if(u.TargetMessageId==mapped.Id && u.SourceAttachmentId is not null)attachments++;
            foreach(var u in attempt.Plan.MailAssetUses)if(u.Row.Source==r.Source && u.Row.Child is { AttachmentId:null } child && r.Message?.Id==child.MessageId)parts++;
            rows[next++]=new(kind,mapped.Id,parent,parts,attachments);
        }
        Array.Sort(rows,static(a,b)=>{var k=a.Kind.CompareTo(b.Kind);return k!=0?k:StringComparer.Ordinal.Compare(a.Id,b.Id);});
        var intent=new SupportedRestoreMailAssetIntent(binding,Array.AsReadOnly(records),Array.AsReadOnly(uses),Array.AsReadOnly(rows));
        return OriginalMailAssetRestoreTransaction.Issue(originalMailAssetRestoreIssuer,this,owned,attempt,requireTarget,intent);
    }
    internal static (int Intent,int Image,long Working,long Staging,int Descriptors) MailOutcomeCapacities(ProfileTransferRestoreInputSession.PeerImportPlan plan)
    {
        if(!plan.HasMailAssets)return(0,0,0,0,0);
        // Pure backend selection refuses unsupported targets before receiver/key/native factories.
        _=ProfileManagedBlobStagingWrite.SelectedNativeObservationKind;
        long chars=0;
        foreach(var root in plan.MailRoots)
        {
            chars=checked(chars+root.Id.Length);
            if(root.Account is { } a)chars=checked(chars+a.DisplayName.Length+a.PrimaryAddress.Length+64);
            if(root.Folder is { } f)chars=checked(chars+f.Name.Length+f.AccountId.Length+64);
            if(root.Message is { } m)chars=checked(chars+m.Id.Length+m.AccountId.Length+m.FolderId.Length+(m.ThreadId?.Length??0)+
                m.From.Length+m.ToJson.Length+m.CcJson.Length+m.Subject.Length+m.Preview.Length+(m.Plain?.Length??0)+(m.Html?.Length??0)+
                (m.ProviderMessageId?.Length??0)+m.BccJson.Length+256);
        }
        foreach(var use in plan.MailAssetUses)
            if(use.Row.Child is { } c)chars=checked(chars+c.MessageId.Length+(c.AttachmentId?.Length??0)+(c.FileName?.Length??0)+
                c.ContentType.Length+(c.ContentId?.Length??0)+(c.Disposition?.Length??0)+256);
        foreach(var record in plan.MailAssets)chars=checked(chars+record.Target.OperationNamespace.Length+256);
        var capacities=MailRestoreProjection.OutcomeCapacities(chars,plan.MailRoots.Count,plan.MailAssetUses.Count,plan.MailAssets.Count);
        return(capacities.Intent,capacities.Image,checked(MailAssetRestoreOutcomeCodec.WorkingCharge(plan.MailAssets.Count,capacities.Intent,capacities.Image)+
            2*(PlatformHistoricalKeyInputBudget.RestoreReceiverAllowance+65536)+plan.MailRoots.Count*8192L+plan.MailAssetUses.Count*8192L+262144),
            MailAssetRestoreOutcomeCodec.StagingCharge(plan.MailAssets.Count,capacities.Intent,capacities.Image),16);
    }
    // Closed compiled projections, not a supplied SQL/AST/schema. Values are
    // parameterized, and every stored text type/byte count precedes materialization.
    private static (string Table,string Key,string[] Fields) MailOutcomeTable(int table) => table switch
    {
        1 => ("accounts","id",["id","display_name","primary_address","provider_kind","is_enabled","account_incarnation_id"]),
        2 => ("folders","id",["id","account_id","name","kind","provider_path","total_count","unread_count"]),
        3 => ("messages","id",["id","account_id","folder_id","thread_id","from_address","to_json","cc_json","subject","body_preview","date_utc","is_read","is_flagged","has_attachments","raw_mime_storage_key","plain_text_body","html_body","is_body_truncated","provider_message_id","bcc_json","has_known_date","content_projection_status","content_diagnostic_codes_json","content_publication_token"]),
        4 => ("mime_parts","message_id",["id","message_id","content_type","file_name","size_bytes","storage_key"]),
        5 => ("attachments","message_id",["id","message_id","file_name","content_type","size_bytes","content_hash","storage_key","mime_metadata_known","content_id","disposition"]),
        6 => ("message_row_incarnations","message_id",["message_id","incarnation"]),
        7 => ("attachment_row_incarnations","attachment_id",["attachment_id","incarnation"]),
        _ => throw InvalidPeerRestore()
    };
    private async Task<IReadOnlyList<SupportedRestoreMailAssetMainRow>> CaptureMailOutcomeRowsAsync(SqliteConnection connection,
        SqliteTransaction transaction,SupportedRestoreMailAssetIntent intent,CancellationToken token)
    {
        var rows=new List<SupportedRestoreMailAssetMainRow>(Math.Min(MailAssetRestoreOutcomeCodec.MaximumMainRows,intent.TargetRows.Count*3+intent.Uses.Count*2));
        long encoded=8192;
        async Task Read(int table,string id,int expected)
        {
            var policy=MailOutcomeTable(table);SqliteCommand? command=null;SqliteDataReader? reader=null;Exception? first=null;var count=0;
            try
            {
                var fields=string.Join(",",policy.Fields.Select(c=>"typeof("+c+"),length(CAST("+c+" AS BLOB)),"+c));
                command=CreateCommand(connection,"SELECT "+fields+" FROM "+policy.Table+" WHERE "+policy.Key+"=$id COLLATE BINARY ORDER BY "+policy.Fields[0]+";",transaction);
                AddParameter(command,"$id",id);reader=await AcquireProfileSqlPhysicalResourceAsync(async()=>await command.ExecuteReaderAsync(token)).ConfigureAwait(false);
                while(await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if(++count>expected || rows.Count==MailAssetRestoreOutcomeCodec.MaximumMainRows)throw InvalidPeerRestore();
                    var cells=new SupportedRestoreMailAssetCell[policy.Fields.Length];
                    for(var c=0;c<cells.Length;c++)
                    {
                        var type=reader.GetString(c*3);encoded=checked(encoded+32);
                        if(type=="null")cells[c]=new(SupportedRestoreMailAssetCellKind.Null,null,0);
                        else if(type=="integer")cells[c]=new(SupportedRestoreMailAssetCellKind.Integer,null,reader.GetInt64(c*3+2));
                        else if(type=="text")
                        {
                            var length=reader.GetInt64(c*3+1);if(length<0 || length>intent.Binding.MaximumMainImageBytes-encoded)throw InvalidPeerRestore();
                            encoded=checked(encoded+length);cells[c]=new(SupportedRestoreMailAssetCellKind.Text,reader.GetString(c*3+2),0);
                        }
                        else throw InvalidPeerRestore();
                        if(encoded>intent.Binding.MaximumMainImageBytes)throw InvalidPeerRestore();
                    }
                    var key=cells[0].Kind==SupportedRestoreMailAssetCellKind.Text?cells[0].Text!:
                        cells[0].Kind==SupportedRestoreMailAssetCellKind.Integer?cells[0].Integer.ToString(CultureInfo.InvariantCulture):throw InvalidPeerRestore();
                    rows.Add(new(table,key,Array.AsReadOnly(cells)));
                }
                if(count!=expected)throw InvalidPeerRestore();
            }
            catch(Exception error){first=error;ProfileMutationDomain.RecordCurrentBodyFailure(error);}
            finally
            {if(reader is not null)try{await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false);}catch(Exception error){first??=error;}
             if(command is not null)try{await RetireProfileSqlResourceAsync(command).ConfigureAwait(false);}catch(Exception error){first??=error;}}
            if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        }
        foreach(var target in intent.TargetRows)
        {
            await Read((int)target.Kind,target.Id,1).ConfigureAwait(false);
            if(target.Kind==SupportedRestoreMailAssetTargetKind.Account && await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM accounts WHERE id=$id COLLATE BINARY AND typeof(is_enabled)='integer' AND is_enabled=0
                    AND account_incarnation_id IS NULL AND provider_kind IN ('AppleMailImport','ThunderbirdImport','Maildir');
                """,token,transaction,("$id",target.Id)).ConfigureAwait(false)!=1)throw InvalidPeerRestore();
            if(target.Kind==SupportedRestoreMailAssetTargetKind.Message)
            {
                await Read(4,target.Id,target.Parts).ConfigureAwait(false);await Read(5,target.Id,target.Attachments).ConfigureAwait(false);
                await Read(6,target.Id,1).ConfigureAwait(false);
            }
        }
        foreach(var use in intent.Uses)if(use.TargetAttachmentId is { } id)await Read(7,id,1).ConfigureAwait(false);
        foreach(var row in rows)if(row.Table is 6 or 7 && (row.Fields[1].Kind!=SupportedRestoreMailAssetCellKind.Text || !MailAssetRestoreOutcomeCodec.Hex(row.Fields[1].Text,32)))throw InvalidPeerRestore();
        return rows.AsReadOnly();
    }
    internal async Task<SupportedRestoreMailAssetOutcomeObservation> ObserveOriginalMailAssetOutcomeAsync(
        SupportedRestoreMailAssetRestartRequest request,Action<SupportedRestoreMailAssetOutcomeObservation> retainKnown,
        CancellationToken token)
    {
        RuleSupportedRestoreMailAssetOutcomeObserver.ValidateRequest(request);
        var root=RuleProfileRootIoAdmission.Current??throw InvalidPeerRestore();
        var loan=ProfileMutationDomain.CurrentPhysicalResources??throw InvalidPeerRestore();
        if(secretStore is null || !options.EncryptAtRest || options.RequiredExistingProfile is not { } profile ||
            profile.InstallationId!=request.InstallationId || profile.ProfileFingerprint!=request.ProfileId || profile.DatabaseEpoch!=request.TargetEpoch)
            throw InvalidPeerRestore();
        var directory=Path.GetDirectoryName(options.DatabasePath)??throw InvalidPeerRestore();
        FreshProfilePhysicalClaim.RequirePrivateDirectory(directory);
        long keyRemaining=checked(2*(PlatformHistoricalKeyInputBudget.RestoreReceiverAllowance+65536));
        void Reserve(long bytes,int references)
        {var amount=checked(bytes+(long)references*IntPtr.Size);if(amount<0 || amount>keyRemaining)throw InvalidPeerRestore();keyRemaining-=amount;}
        void Body(Exception error)=>root.RecordBodyFailure(error);
        void Retirement(Exception error)=>root.RecordRetirementFailure(error);
        ProfileSecretRead.MutableKeyReceiver? blobReceiver=null;
        byte[]? blobKey=null;var retainedWires=new byte[]?[request.MaximumRecords+3];
        var buffers=new MailHistoricalBuffers(retainedWires);root.RetainActualOwner(buffers);
        Exception? firstBody=null;
        SupportedRestoreMailAssetIntent? intent=null;SupportedRestoreMailAssetMainPrecommit? precommit=null;
        SupportedRestoreMailAssetMainTerminal? terminal=null;
        var receipts=new List<SupportedRestoreMailAssetFileAck>(request.MaximumRecords);
        var acknowledged=SupportedRestoreMailAssetAcknowledgement.Unknown;
        SupportedRestoreMailAssetOutcomeObservation Observe(string state)=>new(SupportedRestoreMailAssetMainFact.Unobserved,
            acknowledged,intent,Array.AsReadOnly(receipts.ToArray()),precommit,terminal,state,false);
        async Task<byte[]?> ReadRole(int slot,int records,int intentCap,int imageCap)
        {
            var path=Path.Combine(directory,SupportedRestoreMailAssetOutcomeResource.Leaf(request.MainAttemptId,slot,records));
            if(!SupportedRestoreMailAssetOutcomeResource.Present(path))return null;
            return await Blob.AuthenticatedBlobFileCodec.ReadAsync(path,blobKey!,
                SupportedRestoreMailAssetOutcomeResource.Aad(request.InstallationId,request.ProfileId,request.TargetEpoch,request.MainAttemptId,slot),token,
                SupportedRestoreMailAssetOutcomeResource.Maximum(slot,records,intentCap,imageCap),requireCurrentFormat:true).ConfigureAwait(false);
        }
        try
        {
            // The actual selected Store configuration supplies both names. A
            // saved DTO never chooses a key/provider, host, root or SQL path.
            blobReceiver=SupportedRestoreMailAssetOutcomeResource.CreateKeyReceiver(secretStore,RestoreStagingKeyConfiguration,loan,Reserve,Body,Retirement);
            root.RetainActualOwner(blobReceiver);
            await blobReceiver.ProduceAsync(token).ConfigureAwait(false);blobKey=SupportedRestoreMailAssetOutcomeResource.DecodeActualKey(blobReceiver.Bytes);buffers.Key=blobKey;
            var intentWire=await ReadRole(0,request.MaximumRecords,request.MaximumIntentBytes,request.MaximumMainImageBytes).ConfigureAwait(false);
            retainedWires[0]=intentWire;
            if(intentWire is null)
            {
                // Missing intent grants no no-effect/rollback inference. Other
                // finite names are still checked for an inconsistent saved prefix.
                for(var i=1;i<request.MaximumRecords+3;i++)
                    if(SupportedRestoreMailAssetOutcomeResource.Present(Path.Combine(directory,
                        SupportedRestoreMailAssetOutcomeResource.Leaf(request.MainAttemptId,i,request.MaximumRecords))))throw InvalidPeerRestore();
                var missing=Observe("IntentMissing");retainKnown(missing);return missing;
            }
            intent=MailAssetRestoreOutcomeCodec.DecodeIntent(intentWire,request.MaximumIntentBytes,request.MaximumMainImageBytes);var binding=intent.Binding;
            if(binding.InstallationId!=request.InstallationId || binding.ProfileId!=request.ProfileId || binding.CreationAttemptId!=request.CreationAttemptId ||
                binding.TargetEpoch!=request.TargetEpoch || binding.MainAttemptId!=request.MainAttemptId || binding.Records>request.MaximumRecords ||
                binding.MaximumIntentBytes>request.MaximumIntentBytes || binding.MaximumMainImageBytes>request.MaximumMainImageBytes ||
                binding.KeyConfiguration!=RestoreStagingKeyConfiguration)throw InvalidPeerRestore();
            var intentHash=SupportedRestoreMailAssetOutcomeResource.Hash(intentWire,loan);var prior=intentHash;
            retainKnown(Observe("IntentKnown"));
            var seen=new bool[binding.Records];var hole=false;
            for(var i=0;i<binding.Records;i++)
            {
                var receiptWire=await ReadRole(i+1,binding.Records,binding.MaximumIntentBytes,binding.MaximumMainImageBytes).ConfigureAwait(false);
                retainedWires[i+1]=receiptWire;
                if(receiptWire is null){hole=true;continue;}if(hole)throw InvalidPeerRestore();
                var receipt=MailAssetRestoreOutcomeCodec.DecodeFileAck(receiptWire);
                if(receipt.Binding!=binding || receipt.AcknowledgementOrdinal!=i || seen[receipt.RecordIndex] || receipt.IntentSha256!=intentHash ||
                    receipt.PreviousAckSha256!=prior)throw InvalidPeerRestore();seen[receipt.RecordIndex]=true;
                receipts.Add(receipt);prior=SupportedRestoreMailAssetOutcomeResource.Hash(receiptWire,loan);
                retainKnown(Observe("FilePrefixKnown"));
            }
            for(var i=binding.Records;i<MailAssetRestoreOutcomeCodec.MaximumRecords;i++)
                if(SupportedRestoreMailAssetOutcomeResource.Present(Path.Combine(directory,
                    SupportedRestoreMailAssetOutcomeResource.Leaf(request.MainAttemptId,i+1,MailAssetRestoreOutcomeCodec.MaximumRecords))))throw InvalidPeerRestore();
            var precommitSlot=binding.Records+1;var terminalSlot=binding.Records+2;
            var precommitWire=await ReadRole(precommitSlot,binding.Records,binding.MaximumIntentBytes,binding.MaximumMainImageBytes).ConfigureAwait(false);
            retainedWires[precommitSlot]=precommitWire;
            if(precommitWire is { } image)
            {
                precommit=MailAssetRestoreOutcomeCodec.DecodePrecommit(image,binding.MaximumMainImageBytes);
                if(precommit.Binding!=binding || precommit.IntentSha256!=intentHash || precommit.FinalAckSha256!=prior || receipts.Count!=binding.Records)throw InvalidPeerRestore();
                retainKnown(Observe("PrecommitKnown"));
            }
            var terminalWire=await ReadRole(terminalSlot,binding.Records,binding.MaximumIntentBytes,binding.MaximumMainImageBytes).ConfigureAwait(false);
            retainedWires[terminalSlot]=terminalWire;
            if(terminalWire is { } ending)
            {
                terminal=MailAssetRestoreOutcomeCodec.DecodeTerminal(ending);
                var imageHash=retainedWires[precommitSlot] is { } before?SupportedRestoreMailAssetOutcomeResource.Hash(before,loan):null;
                if(terminal.Binding!=binding || terminal.IntentSha256!=intentHash || terminal.AcknowledgedRecords!=receipts.Count ||
                    terminal.FinalAckSha256!=prior || terminal.PrecommitSha256!=imageHash)throw InvalidPeerRestore();
                acknowledged=SupportedRestoreMailAssetAcknowledgement.Acknowledged;
            }
            var saved=Observe("Unobserved");retainKnown(saved); // survives later original Main/cleanup failure
            var mainState=await ObserveMailOutcomeMainAsync(intent,precommit,request,Reserve,token).ConfigureAwait(false);
            var result=Observe(mainState);retainKnown(result);return result;
        }
        catch(Exception error){firstBody=error;Body(error);throw;}
        finally
        {
            Exception? retirement=null;
            if(loan.FirstRetirementFailure is null && blobReceiver is { } actual)try{await actual.DisposeAsync().ConfigureAwait(false);}catch(Exception error){retirement=error;Retirement(error);}
            // The original codec scopes settled their physical children before
            // returning; a failed provider retirement retains dependent Data.
            if(loan.FirstRetirementFailure is null && (blobReceiver is null || !blobReceiver.HasProviderOperation || blobReceiver.ProviderRetired))
            { buffers.Clear(); }
            if(retirement is not null && firstBody is null)ExceptionDispatchInfo.Capture(retirement).Throw();
        }
    }
    private sealed class MailHistoricalBuffers(byte[]?[] wires)
    {
        internal byte[]? Key;
        internal void Clear()
        { if(Key is { } key){CryptographicOperations.ZeroMemory(key);Key=null;}
          for(var i=0;i<wires.Length;i++)if(wires[i] is { } wire){CryptographicOperations.ZeroMemory(wire);wires[i]=null;} }
    }
    private async Task<string> ObserveMailOutcomeMainAsync(SupportedRestoreMailAssetIntent intent,
        SupportedRestoreMailAssetMainPrecommit? precommit,SupportedRestoreMailAssetRestartRequest request,
        Action<long,int> reserveKey,CancellationToken token)
    {
        var root=RuleProfileRootIoAdmission.Current??throw InvalidPeerRestore();ProfileOwnedDatabaseLease? lifecycle=null;
        IProfileMutationExecution? execution=null;SqliteConnection? connection=null;SqliteTransaction? transaction=null;
        ProfileSecretRead.MutableKeyReceiver? receiver=null;byte[]? actualImage=null,savedImage=null;Exception? first=null;var result="Unavailable";
        try
        {
            if(!File.Exists(options.DatabasePath))
            {if(Directory.Exists(options.DatabasePath) || new FileInfo(options.DatabasePath).LinkTarget is not null)throw InvalidPeerRestore();return "MainMissing";}
            RequireSelectedProfileFiles();lifecycle=await root.AcquireLifecycleAsync(options.DatabasePath,true,token).ConfigureAwait(false);
            execution=lifecycle.EnterExecution();var actualLoan=ProfileMutationDomain.CurrentPhysicalResources??throw InvalidPeerRestore();
            receiver=SupportedRestoreMailAssetOutcomeResource.CreateKeyReceiver(secretStore!,options.EncryptionKeyName,actualLoan,reserveKey,root.RecordBodyFailure,root.RecordRetirementFailure);
            root.RetainActualOwner(receiver);
            await receiver.ProduceAsync(token).ConfigureAwait(false);
            var decoded=SupportedRestoreMailAssetOutcomeResource.DecodeActualKey(receiver.Bytes);CryptographicOperations.ZeroMemory(decoded);
            // Main's original SQLCipher password is the canonical base64 text;
            // the fixed32 decode is validation, never a changed key interpretation.
            var actualPassword=Encoding.ASCII.GetString(receiver.Bytes);
            SqliteRuntime.Initialize();connection=AcquireProfileSqlPhysicalResource(()=>new SqliteConnection(new SqliteConnectionStringBuilder
                {DataSource=options.DatabasePath,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString()));
            await connection.OpenAsync(token).ConfigureAwait(false);
            await ExecuteTaskObservationPragmaAsync(connection,$"PRAGMA key = '{EscapePragmaString(actualPassword)}';",token).ConfigureAwait(false);
            if(string.IsNullOrWhiteSpace(await ScalarAsync<string>(connection,"PRAGMA cipher_version;",token).ConfigureAwait(false)))throw InvalidPeerRestore();
            RequireSelectedProfileFiles();transaction=AcquireProfileSqlPhysicalResource(()=>connection.BeginTransaction(deferred:true));
            var identity=await ReadOriginalObservationIdentityAsync(connection,transaction,token).ConfigureAwait(false);
            var catalog = await ReadExactSelectedCatalogAsync(connection,transaction,token).ConfigureAwait(false);
            if(identity is null || identity.Value.Epoch!=request.TargetEpoch || catalog is not (108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117))throw InvalidPeerRestore();
            await RequireExactSelectedOriginalSchemaAsync(connection,transaction,catalog,token).ConfigureAwait(false);
            var b=intent.Binding;
            var state=await ScalarAsync<long>(connection,"""
                SELECT COALESCE((SELECT CASE state WHEN 'Admitted' THEN 1 WHEN 'Committed' THEN 2 WHEN 'Held' THEN 3 ELSE -1 END
                    FROM restore_import_attempts WHERE id=$attempt AND target_epoch=$target AND target_fence_sha256=$fence AND
                    source_epoch=$source AND manifest_sha256=$manifest AND manifest_items=$items AND policy_version=1),0);
                """,token,transaction,("$attempt",b.MainAttemptId),("$target",b.TargetEpoch),("$fence",b.FenceSha256),
                ("$source",b.SourceEpoch),("$manifest",b.ManifestSha256),("$items",b.ManifestItems)).ConfigureAwait(false);
            var sameId=await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_attempts WHERE id=$id;",token,transaction,("$id",b.MainAttemptId)).ConfigureAwait(false);
            if(state is <0 or >3 || (state==0?sameId!=0:sameId!=1))throw InvalidPeerRestore();
            result=state switch{0=>"AttemptMissing",1=>"Admitted",2=>"Committed",3=>"Held",_=>throw InvalidPeerRestore()};
            if(precommit is not null && state==2)
            {
                var rows=await CaptureMailOutcomeRowsAsync(connection,transaction,intent,token).ConfigureAwait(false);
                actualImage=MailAssetRestoreOutcomeCodec.Encode(new SupportedRestoreMailAssetMainPrecommit(b,precommit.IntentSha256,precommit.FinalAckSha256,rows));
                savedImage=MailAssetRestoreOutcomeCodec.Encode(precommit);
                result=actualImage.AsSpan().SequenceEqual(savedImage)?"CommittedImageExact":"CommittedImageDifferent";
            }
            await transaction.CommitAsync(token).ConfigureAwait(false);return result;
        }
        catch(Exception error){first=error;root.RecordBodyFailure(error);throw;}
        finally
        {
            Exception? retirement=null;
            if(transaction is not null)try{await RetireProfileSqlResourceAsync(transaction).ConfigureAwait(false);}catch(Exception error){retirement??=error;}
            if(connection is not null)try{await RetireProfileSqlResourceAsync(connection).ConfigureAwait(false);}catch(Exception error){retirement??=error;}
            if(execution is not null)try{execution.Dispose();}catch(Exception error){retirement??=error;}
            if(retirement is null && receiver is { } actual)try{await actual.DisposeAsync().ConfigureAwait(false);}catch(Exception error){retirement??=error;}
            if(actualImage is { } a)CryptographicOperations.ZeroMemory(a);if(savedImage is { } s)CryptographicOperations.ZeroMemory(s);
            // Lifecycle is retained by Root's existing lower-owner roster.
            if(retirement is not null){root.RecordRetirementFailure(retirement);if(first is null)ExceptionDispatchInfo.Capture(retirement).Throw();}
        }
    }
}
