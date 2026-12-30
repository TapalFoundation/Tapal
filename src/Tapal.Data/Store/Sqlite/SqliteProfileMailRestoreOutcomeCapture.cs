// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Mail;
using Tapal.Data.Store.Blob;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public ProfileMailOutcomeHistoryCapture ReserveMailOutcomeHistoryCapture(ProfileMutationReadLease actualRead,
        ProfileExportOutputRegistry actualRegistry,ProfileExportOutputRegistry.MailOutcomeHistoryOwnership actualCredit)
    {
        ArgumentNullException.ThrowIfNull(actualRead);ArgumentNullException.ThrowIfNull(actualRegistry);ArgumentNullException.ThrowIfNull(actualCredit);
        actualRead.RequireCurrentOwnership(ProfileMutationParticipant??throw MailHistoryHeld(),this);
        if(options.RequiredExistingProfile is null||!options.EncryptAtRest||secretStore is null)throw MailHistoryHeld();
        var source=new ProfileMailOutcomeHistoryCapture(this,actualRead,actualRegistry,actualCredit);
        try{actualRead.RetainPhysicalOwner(source); // Genuine read owns its blocked close before any physical factory.
            source.Prepare();return source;}
        catch(Exception error){source.ObserveBody(error);source.FinishPreparation();_ = source.DisposeAsync();throw;}
    }
    private static InvalidDataException MailHistoryHeld()=>new("The retained Mail outcome history is incomplete or outside its finite source policy.");

    public sealed class ProfileMailOutcomeHistoryCapture:IAsyncDisposable
    {
        private readonly SqliteLocalMailStore store;
        private readonly ProfileMutationReadLease read;
        private readonly ProfileExportOutputRegistry registry;
        private readonly ProfileExportOutputRegistry.MailOutcomeHistoryOwnership credit;
        private readonly ProfileTransferMailOutcomeHistoryBudget policy;
        private readonly ProfilePhysicalResourceLoan children;
        private readonly object gate=new();
        private readonly TaskCompletionSource prepared=new(TaskCreationOptions.RunContinuationsAsynchronously),closeStart=new(TaskCreationOptions.RunContinuationsAsynchronously),closed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private static readonly AsyncLocal<ProfileMailOutcomeHistoryCapture?> active=new();
        private readonly Attempt?[] attempts;
        private readonly CodecInput input;
        private ProfileManagedBlobSourceRead.Census? census;
        private ProfileExportOutputRegistry.AssetPackProducer? pack;
        private ProfileSecretRead.MutableKeyReceiver? receiver;
        private Task? producer,keyProducer;
        private byte[]? key;
        private AttemptModel? currentModel;
        private byte[]? currentReadWire,creationBytes;
        private sealed class AttemptModel
        {
            internal byte[]?[]? Wires;internal byte[]? IntentWire,Portable;
            internal SupportedRestoreMailAssetIntent? Intent;internal SupportedRestoreMailAssetMainPrecommit? Image;internal SupportedRestoreMailAssetMainTerminal? Terminal;
            internal ProfileTransferMailOutcomeHistoryData? Projected;
        }
        private Exception? bodyFailure,retirementFailure;
        private bool closing;
        private int attemptCount;
        private long physicalBytes,localBytes,portableBytes;
        private string? directory,collectionRoot;
        private readonly BodyAttempt[]? bodyAttempts;
        private readonly BodyCell[]? bodyCells;
        private readonly TaskCompletionSource receiptPhase=new(TaskCreationOptions.RunContinuationsAsynchronously),coverageStart=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ProfileManagedAssetCapture? selectedBody;
        private bool receiptKeyRetired,bodyClosed;
        private int bodyCellCount;
        private ProfileExportOutputRegistry.AssetPackProducer.RecordProducer? currentActualRecord;
        private ProfileTransferMailOutcomeBodyCoverageData? coverageModel;
        private byte[]? coverageWire;
        private sealed class BodyAttempt
        {internal ProfileTransferCapturePackTarget? Target;internal int First,Records,Acknowledged;}
        private sealed class BodyCell
        {internal int Index,Attempt,Type;internal long Length;internal string? FinalKey,Sha,Token;internal bool KnownAck;internal ProfileTransferCapturePackTarget? Target;}
        internal ProfileTransferMailOutcomeBodyCoverageBudget BodyPolicy=>policy.BodyCoverage??throw MailHistoryHeld();
        internal ProfileTransferMailOutcomeBodyCoverageCredits BodyCredits=>credit.Credits.BodyCoverage??throw MailHistoryHeld();
        internal void RequireConfiguredBodyStore(AttachmentBlobStore actual,ProfileMutationReadLease actualRead,ProfileExportOutputRegistry actualRegistry)
        {
            RequireSource();if(policy.BodyCoverage is null||!ReferenceEquals(store.blobStore,actual)||!ReferenceEquals(registry,actualRegistry)||
                !ReferenceEquals(read.Domain,actualRead.Domain))throw MailHistoryHeld();
        }
        internal void BindManagedBody(ProfileManagedAssetCapture actual,SqliteLocalMailStore actualStore,ProfileMutationReadLease actualRead,
            ProfileExportOutputRegistry actualRegistry,ProfileExportOutputRegistry.AssetPackProducer actualPack)
        {
            RequireSource();if(policy.BodyCoverage is null||selectedBody is not null||!ReferenceEquals(store,actualStore)||
                !ReferenceEquals(read,actualRead)||!ReferenceEquals(registry,actualRegistry))throw MailHistoryHeld();
            credit.BindBodyPack(registry,store,actual,actualPack);selectedBody=actual;
        }
        public Task RunReceiptPhaseAsync(Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,CancellationToken,Task> actualObserver,CancellationToken token)
        {
            if(policy.BodyCoverage is null||selectedBody is null)throw MailHistoryHeld();
            try{_ = RunAsync(actualObserver,token);return receiptPhase.Task;}
            catch(Exception error){receiptPhase.TrySetException(error);throw;}
        }
        public Task<ProfileExportPrivateStage.StageFact> CompleteBodyCoverageAsync(ProfileManagedAssetCapture actual,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();RequireSource();
            if(!ReferenceEquals(selectedBody,actual)||!receiptPhase.Task.IsCompletedSuccessfully||!receiptKeyRetired||bodyClosed)throw MailHistoryHeld();
            credit.RequireBodySource(registry,store,actual);actual.RequireClosedBodyCoverage(this);bodyClosed=true;
            coverageStart.TrySetResult();return (Task<ProfileExportPrivateStage.StageFact>)(producer??throw MailHistoryHeld());
        }
        // The cells below retain comparison facts only. Exact current driver/leaf
        // identity is checked by the genuine managed source before any record/cipher factory.
        internal (long Length,string Sha)? PrebindBodyLeaf(ProfileManagedAssetCapture actual,object actualLeaf,
            ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,ProfileManagedBlobSourceRead.Census.LeafResources resources,ProfileTransferAssetType type)
        {
            RequireSource();if(!ReferenceEquals(selectedBody,actual)||!receiptKeyRetired||!receiptPhase.Task.IsCompletedSuccessfully||bodyClosed)throw MailHistoryHeld();
            credit.RequireBodySource(registry,store,actual);(long Length,string Sha)? expected=null;
            for(var i=0;i<bodyCellCount;i++)
            {
                var cell=bodyCells![i];if(!actual.MatchesHistoryBodyLeaf(this,actualLeaf,entry,file,resources,cell.FinalKey!))continue;
                if(cell.Type!=(int)type||cell.Target is not null)throw MailHistoryHeld();
                if(expected is { } prior&&(prior.Length!=cell.Length||prior.Sha!=cell.Sha))throw MailHistoryHeld();
                expected=(cell.Length,cell.Sha!);
            }
            return expected;
        }
        internal void RetainActualBodyTarget(ProfileManagedAssetCapture actual,object actualLeaf,
            ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,ProfileManagedBlobSourceRead.Census.LeafResources resources,
            ProfileTransferCapturePackTarget target,AttachmentBlobStore.ManagedBlobCaptureFact fact)
        {
            RequireSource();if(!ReferenceEquals(selectedBody,actual)||!receiptKeyRetired||bodyClosed)throw MailHistoryHeld();
            credit.RequireBodySource(registry,store,actual);
            for(var i=0;i<bodyCellCount;i++)
            {
                var cell=bodyCells![i];if(!actual.MatchesHistoryBodyLeaf(this,actualLeaf,entry,file,resources,cell.FinalKey!))continue;
                if(cell.Target is not null||target.Root!=ProfileTransferAssetRootKind.ManagedMailboxBlob||target.Type!=(ProfileTransferAssetType)cell.Type||target.Schema!=1||
                    target.PlaintextLength!=cell.Length||target.PlaintextSha256!=cell.Sha||fact.PlaintextLength!=cell.Length||fact.PlaintextSha256!=cell.Sha||
                    fact.SourceFormat!=2||!fact.Authenticated)throw MailHistoryHeld();
                cell.Target=target; // Provisional until the complete physical/census/pack/key source joins.
            }
        }
        public void RetainActualHistoryTarget(ProfileTransferCapturePackTarget target)
        {
            RequireSource();var record=currentActualRecord??throw MailHistoryHeld();var reference=record.Reference;var summary=record.RequireClosedSummary(registry);
            if(bodyAttempts is null||target.ManifestItemId!=reference.PackItemId||target.OperationNamespace!=reference.ArchiveOperationNamespace||target.Root!=reference.Root||
                target.RecordOrdinal!=reference.RecordOrdinal||target.Type!=reference.Type||target.Schema!=summary.Header.PortableContentSchemaVersion||
                target.Disposition!=summary.Header.ReferenceDisposition||target.PlaintextLength!=summary.Terminal.ActualPlaintextLength||target.PlaintextSha256!=summary.Terminal.PlaintextSha256)throw MailHistoryHeld();
            if(target.Type==ProfileTransferAssetType.MailOutcomeHistory)
            {var attempt=bodyAttempts[checked((int)target.RecordOrdinal)];if(attempt.Target is not null)throw MailHistoryHeld();attempt.Target=target;}
            else if(target.Type!=ProfileTransferAssetType.MailOutcomeBodyCoverage||target.RecordOrdinal!=attemptCount)throw MailHistoryHeld();
        }
        private void RetainAuthenticBodyExpectations(SupportedRestoreMailAssetIntent intent,IReadOnlyList<SupportedRestoreMailAssetFileAck> acks)
        {
            if(bodyCells is null)return;var count=intent.Records.Count;if(count>bodyCells.Length-bodyCellCount)throw MailHistoryHeld();
            var attempt=bodyAttempts![attemptCount];attempt.First=bodyCellCount;attempt.Records=count;attempt.Acknowledged=acks.Count;
            for(var i=0;i<count;i++)
            {var record=intent.Records[i];var cell=bodyCells[bodyCellCount++];cell.Index=i;cell.Attempt=attemptCount;cell.Type=record.Type;cell.Length=record.PlaintextLength;
             cell.FinalKey=record.FinalKey;cell.Sha=record.PlaintextSha256;cell.Token=record.PublicationToken;cell.KnownAck=false;
              foreach(var ack in acks)if(ack.RecordIndex==i){cell.KnownAck=true;break;}}
        }
        private ProfileTransferMailOutcomeBodyCoverageData BuildCoverage()
        {
            RequireSource();if(!bodyClosed||!receiptKeyRetired||selectedBody is null||bodyAttempts is null)throw MailHistoryHeld();
            selectedBody.RequireClosedBodyCoverage(this);var result=new ProfileTransferMailOutcomeCoverageAttempt[attemptCount];long known=0,linked=0,linkedKnown=0;
            for(var a=0;a<attemptCount;a++)
            {
                var actual=bodyAttempts[a];var target=actual.Target??throw MailHistoryHeld();var links=new ProfileTransferMailOutcomeBodyLink[actual.Records];known=checked(known+actual.Acknowledged);
                for(var i=0;i<links.Length;i++)
                {var cell=bodyCells![actual.First+i];if(cell.Target is not null){linked++;if(cell.KnownAck)linkedKnown++;}
                 links[i]=new(i,cell.Target,cell.Target is null?0:2,cell.Target is null?0:1);}
                result[a]=new(target,Array.AsReadOnly(links));
            }
            var unresolved=checked(bodyCellCount-linked);var unresolvedKnown=checked(known-linkedKnown);
            return new(credit.PackItemId,credit.ArchiveNamespace,Array.AsReadOnly(result),
                new(0,bodyCellCount,known,linked,linkedKnown,unresolved,unresolvedKnown,true,true,true,true,unresolvedKnown==0,unresolved==0));
        }
        private async Task WriteCoverageAsync(Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,CancellationToken,Task> observer,CancellationToken token)
        {
            coverageModel=BuildCoverage();coverageWire=MailRestoreOutcomeHistoryCodec.EncodeCoverage(coverageModel,policy);
            portableBytes=checked(portableBytes+coverageWire.Length);if(portableBytes>policy.MaximumPortableBytes)throw MailHistoryHeld();
            currentActualRecord=ActualPack.ReserveRecord(new(attemptCount,ProfileTransferAssetType.MailOutcomeBodyCoverage,ProfileTransferAssetReferenceDisposition.Historical,2),BodyCredits.CoverageUpper);
            children.Retain(currentActualRecord);await currentActualRecord.CreateAsync(token).ConfigureAwait(false);
            for(var at=0;at<coverageWire.Length;at+=65536)await currentActualRecord.WriteAsync(coverageWire.AsMemory(at,Math.Min(65536,coverageWire.Length-at)),token).ConfigureAwait(false);
            var known=await currentActualRecord.FinishAsync(token).ConfigureAwait(false);
            if(known.ActualPlaintextLength!=coverageWire.Length||known.PlaintextSha256!=SupportedRestoreMailAssetOutcomeResource.Hash(coverageWire,children))throw MailHistoryHeld();
            await children.RetireAsync(currentActualRecord).ConfigureAwait(false);RequireNoDebt();await observer(currentActualRecord,token).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(coverageWire);coverageWire=null;coverageModel=null;currentActualRecord=null;
        }
        private sealed class Attempt(string id,int records)
        {
            internal readonly string Id=id;
            internal readonly int Records=records;
            internal readonly bool[] Present=new bool[checked(records+3)],Seen=new bool[checked(records+3)];
        }
        internal ProfileMailOutcomeHistoryCapture(SqliteLocalMailStore store,ProfileMutationReadLease read,
            ProfileExportOutputRegistry registry,ProfileExportOutputRegistry.MailOutcomeHistoryOwnership credit)
        {
            this.store=store;this.read=read;this.registry=registry;this.credit=credit;policy=credit.Policy;ActualHistoryTargetRetention=RetainActualHistoryTarget;
            credit.BindSource(registry,store,this);children=new(ObserveRetirement);
            attempts=new Attempt?[policy.MaximumAttempts];input=new(this,Math.Max(8192,Math.Max(policy.MaximumIntentBytes,policy.MaximumMainImageBytes)));
            if(policy.BodyCoverage is { } bodyPolicy)
            {
                bodyAttempts=new BodyAttempt[policy.MaximumAttempts];for(var i=0;i<bodyAttempts.Length;i++)bodyAttempts[i]=new();
                bodyCells=new BodyCell[bodyPolicy.MaximumExpectedRecords];for(var i=0;i<bodyCells.Length;i++)bodyCells[i]=new();
            }
            closeRunner=CloseAsync();
        }
        internal void Prepare()
        {
            try
            {
                RequireSource();var existing=store.options.RequiredExistingProfile??throw MailHistoryHeld();
                directory=Path.GetDirectoryName(store.options.DatabasePath)??throw MailHistoryHeld();
                var profile=Path.GetDirectoryName(directory)??throw MailHistoryHeld();collectionRoot=Path.GetDirectoryName(profile)??throw MailHistoryHeld();
                if(Path.GetFileName(directory)!="store"||Path.GetFileName(profile)!=existing.ProfileFingerprint||Path.GetFileName(collectionRoot)!="profiles-v1")throw MailHistoryHeld();
                census=ProfileManagedBlobSourceRead.ReserveCensus(directory,new(1,3,policy.MaximumTopLevelEntries,policy.MaximumSourceNameBytes,policy.MaximumCensusWorkingBytes),
                    ProfileManagedBlobSourceRead.CensusTraversal.TopLevelOnly,ObserveBody,ObserveRetirement);
                children.Retain(census);
                receiver=SupportedRestoreMailAssetOutcomeResource.CreateKeyReceiver(store.secretStore!,store.blobStore.RestoreStagingKeyConfiguration,children,ReserveKey,ObserveBody,ObserveRetirement);
                children.Retain(receiver);
                pack=credit.Pack;
            }
            finally{prepared.TrySetResult();}
        }
        internal void FinishPreparation()=>prepared.TrySetResult();
        public ProfileManagedBlobSourceRead.CensusObservation? KnownCensus {get;private set;}
        public ProfileExportPrivateStage.StageFact? KnownPack {get;private set;}
        public long CapturedAttempts=>attemptCount;
        public ProfileExportOutputRegistry.AssetPackProducer ActualPack=>pack??throw MailHistoryHeld();
        public Action<ProfileTransferCapturePackTarget> ActualHistoryTargetRetention {get;}
        public Task<ProfileExportPrivateStage.StageFact> RunAsync(
            Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,CancellationToken,Task> closedRecordObserver,CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(closedRecordObserver);RequireNotProducer();RequireSource();
            TaskCompletionSource start;Task<ProfileExportPrivateStage.StageFact> actual;
            lock(gate)
            {if(closing||producer is not null||!prepared.Task.IsCompletedSuccessfully)throw MailHistoryHeld();
             start=new(TaskCreationOptions.RunContinuationsAsynchronously);actual=ProduceAsync(start.Task,closedRecordObserver,token);producer=actual;}
            start.TrySetResult();return actual;
        }
        private async Task<ProfileExportPrivateStage.StageFact> ProduceAsync(Task start,
            Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,CancellationToken,Task> observer,CancellationToken token)
        {
            await start.ConfigureAwait(false);
            return await read.RunRetainedAsync(store.ProfileMutationParticipant??throw MailHistoryHeld(),store,async()=>
            {
                var prior=active.Value;active.Value=this;
                try
                {
                    RequireSource();await ActualPack.CreateAsync(token).ConfigureAwait(false);
                    KnownCensus=await (census??throw MailHistoryHeld()).RunAsync(async(entry,file,resources,cancellation)=>
                    {
                        if(entry.RelativeComponents.Count!=1)throw MailHistoryHeld();var name=entry.RelativeComponents[0];
                        if(!name.StartsWith("mail-assets",StringComparison.OrdinalIgnoreCase)&&!name.StartsWith(".mail-assets",StringComparison.OrdinalIgnoreCase))return;
                        if(entry.Directory||file is null)throw MailHistoryHeld();var hint=Hint(name);
                        var existing=FindAttempt(hint.Attempt);
                        if(existing is null)
                        {
                            if(attemptCount>=attempts.Length)throw MailHistoryHeld();
                            existing=await CaptureAttemptAsync(hint.Attempt,observer,cancellation).ConfigureAwait(false);
                            attempts[attemptCount++]=existing;
                        }
                        var slot=Slot(hint.Role,existing.Records);
                        if(existing.Seen[slot]||!existing.Present[slot])throw MailHistoryHeld();existing.Seen[slot]=true;
                    },token).ConfigureAwait(false);
                    if(!KnownCensus.RootPresent)throw MailHistoryHeld();
                    for(var a=0;a<attemptCount;a++)for(var s=0;s<attempts[a]!.Present.Length;s++)
                        if(attempts[a]!.Present[s]!=attempts[a]!.Seen[s])throw MailHistoryHeld();
                    // Genuine cursor EOF/root verification and its cached close
                    // settle before a receipt pack is allowed to complete.
                    await children.RetireAsync(census).ConfigureAwait(false);RequireNoDebt();
                    if(bodyCells is not null)
                    {
                        if(currentModel is not null||currentReadWire is not null)throw MailHistoryHeld();
                        await children.RetireAsync(receiver??throw MailHistoryHeld()).ConfigureAwait(false);RequireNoDebt();
                        input.ClearAll();if(key is not null)CryptographicOperations.ZeroMemory(key);key=null;receiptKeyRetired=true;
                        receiptPhase.TrySetResult();await coverageStart.Task.ConfigureAwait(false);RequireNoDebt();
                        await WriteCoverageAsync(observer,token).ConfigureAwait(false);
                    }
                    KnownPack=await ActualPack.FinishAsync(token).ConfigureAwait(false);
                    await ActualPack.DisposeAsync().ConfigureAwait(false);RequireNoDebt();return KnownPack;
                }
                catch(Exception error){ObserveBody(error);receiptPhase.TrySetException(error);throw;}
                finally{active.Value=prior;}
            },token).ConfigureAwait(false);
        }
        private Attempt? FindAttempt(string id)
        {for(var i=0;i<attemptCount;i++)if(attempts[i]!.Id==id)return attempts[i];return null;}
        private static (string Attempt,string Role) Hint(string name)
        {
            // Names route AAD only. Atomic leftovers never establish a receipt.
            if(!name.StartsWith("mail-assets.",StringComparison.Ordinal)||name.Length<54||!name.EndsWith(".v1.blob",StringComparison.Ordinal)||name[44]!='.')throw MailHistoryHeld();
            var attempt=name.Substring(12,32);if(!MailAssetRestoreOutcomeCodec.Hex(attempt,32))throw MailHistoryHeld();
            var role=name.Substring(45,name.Length-53);if(role is not("intent" or "precommit" or "terminal"))
            {if(!role.StartsWith("file-",StringComparison.Ordinal)||!int.TryParse(role.AsSpan(5),NumberStyles.None,CultureInfo.InvariantCulture,out var n)||n is <0 or >128||role!="file-"+n.ToString(CultureInfo.InvariantCulture))throw MailHistoryHeld();}
            return(attempt,role);
        }
        private static int Slot(string role,int records)
        {
            if(role=="intent")return 0;if(role=="precommit")return records+1;if(role=="terminal")return records+2;
            var slot=checked(int.Parse(role.AsSpan(5),CultureInfo.InvariantCulture)+1);if(slot>records)throw MailHistoryHeld();return slot;
        }
        private async Task<Attempt> CaptureAttemptAsync(string attempt,
            Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,CancellationToken,Task> observer,CancellationToken token)
        {
            RequireSource();RequireNoDebt();var current=store.options.RequiredExistingProfile??throw MailHistoryHeld();
            var creation=await ReadCreationAsync(token).ConfigureAwait(false);
            if(key is null)
            {keyProducer=receiver!.ProduceAsync(token);await keyProducer.ConfigureAwait(false);if(!receiver.ProviderRetired)throw MailHistoryHeld();key=SupportedRestoreMailAssetOutcomeResource.DecodeActualKey(receiver.Bytes);RequireNoDebt();}
            byte[]? intentWire=null,portable=null;byte[]?[]? wires=null;
            SupportedRestoreMailAssetIntent? intent=null;SupportedRestoreMailAssetMainPrecommit? image=null;SupportedRestoreMailAssetMainTerminal? terminal=null;
            ProfileTransferMailOutcomeHistoryData? projected=null;ProfileExportOutputRegistry.AssetPackProducer.RecordProducer? record=null;
            var model=new AttemptModel();currentModel=model;Exception? attemptFailure=null;
            try
            {
                intentWire=await ReadRoleAsync(attempt,"intent",0,policy.MaximumIntentBytes,token).ConfigureAwait(false)??throw MailHistoryHeld();
                model.IntentWire=intentWire;intent=model.Intent=MailAssetRestoreOutcomeCodec.DecodeIntentBounded(intentWire,policy.MaximumIntentBytes,policy.MaximumMainImageBytes,policy.MaximumRecords,policy.MaximumUses,policy.MaximumTargetRows);
                var b=intent.Binding;
                if(b.InstallationId!=current.InstallationId||b.ProfileId!=current.ProfileFingerprint||b.CreationAttemptId!=creation||b.TargetEpoch!=current.DatabaseEpoch||
                    b.MainAttemptId!=attempt||b.KeyConfiguration!=store.blobStore.RestoreStagingKeyConfiguration||b.Records>policy.MaximumRecords||
                    intent.Uses.Count>policy.MaximumUses||intent.TargetRows.Count>policy.MaximumTargetRows)throw MailHistoryHeld();
                var summary=new Attempt(attempt,b.Records);wires=model.Wires=new byte[]?[b.Records+3];wires[0]=intentWire;
                var roles=new ProfileTransferMailOutcomeHistoryRole[wires.Length];
                var byOrdinal=new SupportedRestoreMailAssetFileAck?[b.Records];var ackCount=0;
                for(var slot=0;slot<wires.Length;slot++)
                {
                    var wire=slot==0?intentWire:await ReadRoleAsync(attempt,slot==b.Records+1?"precommit":slot==b.Records+2?"terminal":"file-"+(slot-1).ToString(CultureInfo.InvariantCulture),slot,
                        SupportedRestoreMailAssetOutcomeResource.Maximum(slot,b.Records,b.MaximumIntentBytes,b.MaximumMainImageBytes),token).ConfigureAwait(false);
                    wires[slot]=wire;summary.Present[slot]=wire is not null;
                    if(wire is null){roles[slot]=new(slot,ProfileTransferMailOutcomeRolePresence.ObservedMissing,null,null);continue;}
                    var hash=SupportedRestoreMailAssetOutcomeResource.Hash(wire,children);RequireNoDebt();roles[slot]=new(slot,ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent,wire.Length,hash);
                    if(slot>0&&slot<=b.Records)
                    {var ack=MailAssetRestoreOutcomeCodec.DecodeFileAck(wire);if(ack.Binding!=b||ack.AcknowledgementOrdinal!=slot-1||ack.AcknowledgementOrdinal<0||ack.AcknowledgementOrdinal>=byOrdinal.Length||byOrdinal[ack.AcknowledgementOrdinal] is not null)throw MailHistoryHeld();byOrdinal[ack.AcknowledgementOrdinal]=ack;ackCount++;}
                    else if(slot==b.Records+1){image=model.Image=MailAssetRestoreOutcomeCodec.DecodePrecommitBounded(wire,b.MaximumMainImageBytes,policy.MaximumRecords,policy.MaximumMainRows);if(image.Binding!=b||image.Rows.Count>policy.MaximumMainRows)throw MailHistoryHeld();}
                    else if(slot==b.Records+2){terminal=model.Terminal=MailAssetRestoreOutcomeCodec.DecodeTerminal(wire);if(terminal.Binding!=b)throw MailHistoryHeld();}
                }
                var acks=new SupportedRestoreMailAssetFileAck[ackCount];for(var i=0;i<ackCount;i++)acks[i]=byOrdinal[i]??throw MailHistoryHeld();
                projected=model.Projected=MailRestoreOutcomeHistoryCodec.Project(intent,Array.AsReadOnly(roles),Array.AsReadOnly(acks),image,terminal);
                RetainAuthenticBodyExpectations(intent,acks);
                portable=model.Portable=MailRestoreOutcomeHistoryCodec.Encode(projected,policy);portableBytes=checked(portableBytes+portable.Length);
                if(portableBytes>policy.MaximumPortableBytes)throw MailHistoryHeld();
                record=ActualPack.ReserveRecord(new(attemptCount,ProfileTransferAssetType.MailOutcomeHistory,ProfileTransferAssetReferenceDisposition.Historical,1),credit.Credits.PortableBytesPerAttempt);
                currentActualRecord=record;children.Retain(record);await record.CreateAsync(token).ConfigureAwait(false);
                for(var offset=0;offset<portable.Length;offset+=65536)await record.WriteAsync(portable.AsMemory(offset,Math.Min(65536,portable.Length-offset)),token).ConfigureAwait(false);
                var known=await record.FinishAsync(token).ConfigureAwait(false);
                if(known.ActualPlaintextLength!=portable.Length||known.PlaintextSha256!=SupportedRestoreMailAssetOutcomeResource.Hash(portable,children))throw MailHistoryHeld();
                await children.RetireAsync(record).ConfigureAwait(false);RequireNoDebt();await observer(record,token).ConfigureAwait(false);
                return summary;
            }
            catch(Exception error){attemptFailure=error;ObserveBody(error);throw;}
            finally
            {
                try
                {
                // Only settled children permit the serial model/byte arena to
                // be cleared. Debt preserves all dependent aliases for close.
                if(children.FirstRetirementFailure is null)
                {
                    if(record is not null)await children.RetireAsync(record).ConfigureAwait(false);
                    if(wires is not null)foreach(var wire in wires)if(wire is not null)CryptographicOperations.ZeroMemory(wire);
                    if(wires is null&&intentWire is not null)CryptographicOperations.ZeroMemory(intentWire);
                    if(portable is not null)CryptographicOperations.ZeroMemory(portable);
                    if(wires is not null)Array.Clear(wires);projected=null;intent=null;image=null;terminal=null;
                    model.Wires=null;model.IntentWire=model.Portable=null;model.Intent=null;model.Image=null;model.Terminal=null;model.Projected=null;currentModel=null;currentActualRecord=null;
                }
                }
                catch(Exception error){ObserveRetirement(error);if(attemptFailure is null)throw;}
            }
        }
        private async Task<string> ReadCreationAsync(CancellationToken token)
        {
            var b=store.options.RequiredExistingProfile??throw MailHistoryHeld();
            var source=ProfileManagedBlobSourceRead.Reserve(collectionRoot!,new[]{b.ProfileFingerprint+".creation.v1"},ObserveBody,ObserveRetirement);children.Retain(source);
            var bytes=creationBytes=new byte[176];Exception? first=null;
            try
            {
                var text=await source.RunExistingReadAsync(async(file,cancellation)=>
                {if(file.Length>bytes.Length)throw MailHistoryHeld();physicalBytes=checked(physicalBytes+file.Length);if(physicalBytes>policy.MaximumAuthenticatedInputBytes)throw MailHistoryHeld();
                 var offset=0;while(offset<file.Length){var n=await file.ReadAsync(bytes.AsMemory(offset,checked((int)file.Length-offset)),cancellation).ConfigureAwait(false);if(n<=0)throw MailHistoryHeld();offset+=n;}
                 if(await file.ReadAsync(input.Trailing,cancellation).ConfigureAwait(false)!=0)throw MailHistoryHeld();return Encoding.UTF8.GetString(bytes,0,offset);},token).ConfigureAwait(false)??throw MailHistoryHeld();
                await children.RetireAsync(source).ConfigureAwait(false);RequireNoDebt();
                var prefix="TPFC1|"+b.InstallationId+"|"+b.ProfileFingerprint+"|";var suffix="\nEPOCH|"+b.DatabaseEpoch+"\n";
                if(text.Length!=prefix.Length+32+suffix.Length||!text.StartsWith(prefix,StringComparison.Ordinal)||!text.EndsWith(suffix,StringComparison.Ordinal))throw MailHistoryHeld();
                var attempt=text.Substring(prefix.Length,32);if(!MailAssetRestoreOutcomeCodec.Hex(attempt,32))throw MailHistoryHeld();return attempt;
            }
            catch(Exception error){first=error;ObserveBody(error);throw;}
            finally
            {
                try{await children.RetireAsync(source).ConfigureAwait(false);RequireNoDebt();CryptographicOperations.ZeroMemory(bytes);creationBytes=null;}
                catch(Exception error){ObserveRetirement(error);if(first is null)throw;}
            }
        }
        private async Task<byte[]?> ReadRoleAsync(string attempt,string role,int slot,int maximum,CancellationToken token)
        {
            RequireSource();RequireNoDebt();var b=store.options.RequiredExistingProfile??throw MailHistoryHeld();
            var source=ProfileManagedBlobSourceRead.Reserve(directory!,new[]{"mail-assets."+attempt+"."+role+".v1.blob"},ObserveBody,ObserveRetirement);children.Retain(source);
            Exception? first=null;
            try
            {
                return await source.RunExistingReadAsync(async(file,cancellation)=>
                {
                    physicalBytes=checked(physicalBytes+file.Length);if(physicalBytes>policy.MaximumAuthenticatedInputBytes)throw MailHistoryHeld();
                    input.Begin(file,maximum,SupportedRestoreMailAssetOutcomeResource.Aad(b.InstallationId,b.ProfileFingerprint,b.DatabaseEpoch,attempt,slot));
                    var hash=ProfilePhysicalResourceScope<IncrementalHash>.Create(()=>IncrementalHash.CreateHash(HashAlgorithmName.SHA256),children);
                    Exception? helperFailure=null;
                    try
                    {await AuthenticatedBlobFileCodec.CopyBorrowedProfileCaptureAsync(input,file,input.Binding,true,hash.Value,cancellation).ConfigureAwait(false);
                     await input.RetireCipherAsync().ConfigureAwait(false);await hash.DisposeAsync().ConfigureAwait(false);RequireNoDebt();
                     var wire=new byte[input.Count];currentReadWire=wire;input.Buffer.AsSpan(0,input.Count).CopyTo(wire);return wire;}
                    catch(Exception error){helperFailure=error;hash.RecordBodyFailure(error);ObserveBody(error);throw;}
                    finally
                    {try{await input.RetireCipherAsync().ConfigureAwait(false);await hash.DisposeAsync().ConfigureAwait(false);RequireNoDebt();}
                     catch(Exception error){ObserveRetirement(error);if(helperFailure is null)throw;}}
                },token).ConfigureAwait(false);
            }
            catch(Exception error){first=error;ObserveBody(error);throw;}
            finally
            {
                try
                {await children.RetireAsync(source).ConfigureAwait(false);RequireNoDebt();input.ClearRole();
                 if(first is not null&&currentReadWire is not null)CryptographicOperations.ZeroMemory(currentReadWire);currentReadWire=null;}
                catch(Exception error){ObserveRetirement(error);if(first is null)throw;}
            }
        }
        private long keyCredit=1267788;
        private void ReserveKey(long bytes,int references)
        {var charge=checked(bytes+(long)references*IntPtr.Size);if(charge<0||charge>keyCredit)throw MailHistoryHeld();keyCredit-=charge;}
        private void RequireSource()
        {credit.RequireSource(registry,store,this);read.RequireCurrentOwnership(store.ProfileMutationParticipant??throw MailHistoryHeld(),store);if(retirementFailure is not null)throw MailHistoryHeld();}
        private void RequireNoDebt(){if((children.FirstRetirementFailure??retirementFailure) is { } failure)ExceptionDispatchInfo.Capture(failure).Throw();}
        internal void ObserveBody(Exception error){bodyFailure??=error;read.RecordBodyFailure(error);ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        private void ObserveRetirement(Exception error){retirementFailure??=error;read.RecordRetirementFailure(error);}
        private void RequireNotProducer(){if(ReferenceEquals(active.Value,this))throw MailHistoryHeld();}
        public ValueTask DisposeAsync()
        {RequireNotProducer();lock(gate){closing=true;if(bodyCells is not null&&!coverageStart.Task.IsCompleted)coverageStart.TrySetException(MailHistoryHeld());closeStart.TrySetResult();return new(closed.Task);}}
        private async Task CloseAsync()
        {
            await closeStart.Task.ConfigureAwait(false);await prepared.Task.ConfigureAwait(false);
            try
            {
                if(producer is not null)try{await producer.ConfigureAwait(false);}catch(Exception){ }
                if(pack is not null)await pack.DisposeAsync().ConfigureAwait(false);
                await children.DisposeAsync().ConfigureAwait(false);RequireNoDebt();
                if(creationBytes is not null)CryptographicOperations.ZeroMemory(creationBytes);creationBytes=null;
                if(currentReadWire is not null)CryptographicOperations.ZeroMemory(currentReadWire);currentReadWire=null;
                if(currentModel is { } model){if(model.Wires is not null)foreach(var bytes in model.Wires)if(bytes is not null)CryptographicOperations.ZeroMemory(bytes);
                    if(model.IntentWire is not null)CryptographicOperations.ZeroMemory(model.IntentWire);if(model.Portable is not null)CryptographicOperations.ZeroMemory(model.Portable);currentModel=null;}
                input.ClearAll();if(key is not null)CryptographicOperations.ZeroMemory(key);key=null;Array.Clear(attempts);
                if(coverageWire is not null)CryptographicOperations.ZeroMemory(coverageWire);coverageWire=null;coverageModel=null;currentActualRecord=null;
                if(bodyCells is not null)foreach(var cell in bodyCells){cell.FinalKey=cell.Sha=cell.Token=null;cell.Target=null;}
                if(bodyAttempts is not null)foreach(var attempt in bodyAttempts)attempt.Target=null;
                // Only this exact nonce-bound source reaches settlement, after
                // its real producer/EOF, pack and all provider/crypto/native
                // children have successfully joined. Body/debt cannot release it.
                if(producer is {IsCompletedSuccessfully:true}&&KnownCensus is {RootPresent:true}&&KnownPack is not null&&bodyFailure is null&&retirementFailure is null)
                    credit.SettleSource(registry,store,this);
                closed.TrySetResult();
            }
            catch(Exception error){ObserveRetirement(error);closed.TrySetException(retirementFailure??error);}
        }
        private sealed class CodecInput:AuthenticatedBlobFileCodec.IProfileCaptureInput
        {
            private readonly ProfileMailOutcomeHistoryCapture owner;
            private FileStream? file;
            private ProfilePhysicalResourceScope<AesGcm>? cipher;
            internal readonly byte[] Buffer;
            internal int Count;
            internal string Binding {get;private set;}="";
            internal CodecInput(ProfileMailOutcomeHistoryCapture owner,int maximum){this.owner=owner;Buffer=new byte[maximum];}
            public long? ExpectedLength=>null;
            public long MaximumLength {get;private set;}
            public bool ZeroConsumedChunks=>true;
            public bool RequireCurrentAuthenticatedFormat=>true;
            public byte[] Prefix {get;}=new byte[8];public byte[] Integer {get;}=new byte[4];public byte[] NoncePrefix {get;}=new byte[8];public byte[] Nonce {get;}=new byte[12];
            public byte[] Aad {get;}=new byte[40];public byte[] BindingDigest {get;}=new byte[32];public byte[] Ciphertext {get;}=new byte[65536];public byte[] Plaintext {get;}=new byte[65536];
            public byte[] Tag {get;}=new byte[16];public byte[] Trailing {get;}=new byte[1];public byte[] Digest {get;}=new byte[32];
            public AttachmentBlobStore.ManagedBlobCaptureFact? KnownContent {set{ }}
            internal void Begin(FileStream actual,int maximum,string binding){if(file is not null||cipher is not null||maximum>Buffer.Length)throw MailHistoryHeld();file=actual;MaximumLength=maximum;Binding=binding;Count=0;}
            public void RequireSource(FileStream actual){owner.RequireSource();if(!ReferenceEquals(file,actual)||!ReferenceEquals(active.Value,owner))throw MailHistoryHeld();}
            public long SourceLength(FileStream actual){RequireSource(actual);return actual.Length;}
            public void ResetSource(FileStream actual){RequireSource(actual);actual.Position=0;}
            public Task<int> ReadAsync(FileStream actual,Memory<byte> destination,CancellationToken token){RequireSource(actual);return actual.ReadAsync(destination,token).AsTask();}
            public Task WriteAsync(ReadOnlyMemory<byte> bytes,CancellationToken token)
            {token.ThrowIfCancellationRequested();RequireSource(file!);if(bytes.Length>MaximumLength-Count)throw MailHistoryHeld();bytes.Span.CopyTo(Buffer.AsSpan(Count));Count+=bytes.Length;
             owner.localBytes=checked(owner.localBytes+bytes.Length);if(owner.localBytes>owner.policy.MaximumLocalPlaintextBytes)throw MailHistoryHeld();return Task.CompletedTask;}
            public Task<AesGcm> ReadExistingCipherAsync(string binding,CancellationToken token)
            {
                token.ThrowIfCancellationRequested();RequireSource(file!);if(binding!=Binding||cipher is not null||owner.key is null)throw MailHistoryHeld();
                using(var hash=ProfilePhysicalResourceScope<IncrementalHash>.Create(()=>IncrementalHash.CreateHash(HashAlgorithmName.SHA256),owner.children))
                {var bytes=Encoding.UTF8.GetBytes(binding);try{hash.Value.AppendData(bytes);if(hash.Value.GetHashAndReset(BindingDigest)!=32)throw MailHistoryHeld();}catch(Exception error){hash.RecordBodyFailure(error);throw;}finally{CryptographicOperations.ZeroMemory(bytes);}}
                owner.RequireNoDebt();cipher=ProfilePhysicalResourceScope<AesGcm>.Create(()=>new AesGcm(owner.key,16),owner.children);return Task.FromResult(cipher.Value);
            }
            public void RecordBody(Exception error)=>owner.ObserveBody(error);public void RecordRetirement(Exception error)=>owner.ObserveRetirement(error);
            internal async Task RetireCipherAsync(){if(cipher is not null){await cipher.DisposeAsync().ConfigureAwait(false);owner.RequireNoDebt();cipher=null;}}
            internal void ClearRole(){owner.RequireNoDebt();CryptographicOperations.ZeroMemory(Buffer);file=null;Binding="";Count=0;}
            internal void ClearAll(){ClearRole();foreach(var bytes in new[]{Prefix,Integer,NoncePrefix,Nonce,Aad,BindingDigest,Ciphertext,Plaintext,Tag,Trailing,Digest})CryptographicOperations.ZeroMemory(bytes);}
        }
    }
}
