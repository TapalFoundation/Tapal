// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Mail;
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store;

// Only the original store's nonce-issued transaction creates this resource.
// Root retains its cached retirement before any key or publication factory.
internal sealed class SupportedRestoreMailAssetOutcomeResource : IAsyncDisposable
{
    private readonly SqliteLocalMailStore.OriginalMailAssetRestoreTransaction original;
    private readonly string directory;
    private readonly SupportedRestoreMailAssetOutcomeBinding binding;
    private readonly SupportedRestoreMailAssetIntent plannedIntent;
    private readonly LivePublicationCell[] livePublications;
    private readonly IReadOnlyList<ISupportedRestoreMailAssetLivePublicationObservation> liveView;
    internal sealed class LivePublicationCell : ISupportedRestoreMailAssetLivePublicationObservation
    {
        private readonly SupportedRestoreMailAssetOutcomeResource issuer;
        private readonly byte[] native=new byte[48],digest=new byte[32];
        private int published,nativeKnown,digestKnown,digestAttempted;
        private SqliteLocalMailStore.SelectedStagingWriter? writer;
        private ProfileManagedBlobStagingWrite? publisher;
        internal LivePublicationCell(SupportedRestoreMailAssetOutcomeResource issuer,
            SupportedRestoreMailAssetOutcomeBinding binding,SupportedRestoreMailAssetRecord record)
        {
            this.issuer=issuer;Binding=binding;Record=record;
            NativeObservation=Array.AsReadOnly(native);NativeObservationDigest=Array.AsReadOnly(digest);
        }
        public SupportedRestoreMailAssetOutcomeBinding Binding { get; }
        public SupportedRestoreMailAssetRecord Record { get; }
        public bool KnownPublished=>Volatile.Read(ref published)==1;
        public bool NativeObservationKnown=>Volatile.Read(ref nativeKnown)==1;
        public bool NativeObservationDigestKnown=>Volatile.Read(ref digestKnown)==1;
        public IReadOnlyList<byte> NativeObservation { get; }
        public IReadOnlyList<byte> NativeObservationDigest { get; }
        internal ReadOnlySpan<byte> NativeBytes=>native;
        internal ReadOnlySpan<byte> DigestBytes=>digest;
        internal bool IsBoundTo(SqliteLocalMailStore.SelectedStagingWriter actual,ProfileManagedBlobStagingWrite nativeOwner)=>
            ReferenceEquals(writer,actual) && ReferenceEquals(publisher,nativeOwner);
        internal void BindActualPublisher(SqliteLocalMailStore.SelectedStagingWriter actual,ProfileManagedBlobStagingWrite nativeOwner)
        {
            if(writer is not null || publisher is not null)throw Held();
            issuer.RequireIssuedLiveCell(this,actual,nativeOwner);
            writer=actual;publisher=nativeOwner; // Borrowed original owner; no retirement authority.
        }
        internal void RetainKnownNative()
        {
            // The nonce-issued resource prebound this exact native owner before
            // Create/Publish. No path, source, epoch, DTO or callback is consulted.
            var actual=publisher;if(actual is null || !actual.KnownPublished || KnownPublished)return;
            Volatile.Write(ref published,1);
            actual.CopyKnownPublicationObservation(native);Volatile.Write(ref nativeKnown,1);
        }
        internal void CompleteNativeDigest()
        {
            if(!NativeObservationKnown || Volatile.Read(ref digestAttempted)==1)return;
            Volatile.Write(ref digestAttempted,1); // A failed digest attempt is not retried.
            MailAssetRestoreOutcomeCodec.CopyNativeObservationDigest(native,digest);
            Volatile.Write(ref digestKnown,1);
        }
    }
    private ProfilePhysicalResourceLoan? physical;
    private readonly AuthenticatedBlobFileCodec.RestorePublicationCustody[] custody;
    private readonly byte[]?[] wires;
    private readonly SupportedRestoreMailAssetFileAck?[] fileAcks;
    private readonly bool[] acknowledgedRecords;
    private readonly bool[] attemptedRoles;
    private readonly object closeGate=new();
    private long keyRemaining;
    private ProfileSecretRead.MutableKeyReceiver? receiver;
    private byte[]? key, readback;
    private SupportedRestoreMailAssetIntent? intent;
    private SupportedRestoreMailAssetMainPrecommit? precommit;
    private SupportedRestoreMailAssetMainTerminal? terminal;
    private string? intentSha, precommitSha;
    private string lastAck = string.Empty;
    private int ackCount, durableAck;
    private SupportedRestoreMailAssetOutcomeObservation prefix=null!,commitUnknown=null!,rollbackUnknown=null!,rollbackUnconfirmed=null!;
    private SupportedRestoreMailAssetOutcomeObservation? terminalAcknowledged,closedObservation;
    private Task? close;
    private Exception? bodyFailure, retirementFailure;
    internal SupportedRestoreFileEffectObservation PhysicalUncertainty { get; } =
        new(new IOException("The original MailV1 publication effect remains unconfirmed."));
    internal SupportedRestoreMailAssetOutcomeResource(SqliteLocalMailStore.OriginalMailAssetRestoreTransaction original,
        string actualDirectory, SupportedRestoreMailAssetIntent actualIntent)
    {
        this.original=original; directory=actualDirectory; binding=actualIntent.Binding;plannedIntent=actualIntent;
        MailAssetRestoreOutcomeCodec.ValidateBinding(binding);
        if(directory.Length>4096 || actualIntent.Records.Count!=binding.Records)throw Held();
        livePublications=new LivePublicationCell[binding.Records];
        for(var i=0;i<livePublications.Length;i++)
        {
            var record=actualIntent.Records[i];if(record.Index!=i)throw Held();
            livePublications[i]=new(this,binding,record);
        }
        liveView=Array.AsReadOnly(livePublications);
        custody=new AuthenticatedBlobFileCodec.RestorePublicationCustody[binding.Records+3];
        wires=new byte[binding.Records+3][]; fileAcks=new SupportedRestoreMailAssetFileAck[binding.Records];
        acknowledgedRecords=new bool[binding.Records];
        attemptedRoles=new bool[binding.Records+3];
        keyRemaining=checked(PlatformHistoricalKeyInputBudget.RestoreReceiverAllowance+65536);
        for(var i=0;i<custody.Length;i++)custody[i]=new(PhysicalUncertainty);
        RetainPrefixObservation();
    }
    internal void BindActualPhysical(ProfilePhysicalResourceLoan actual)
    { original.RequireOriginal(); if (physical is not null || close is not null || !ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources,actual)) throw Held(); physical=actual; }
    private static InvalidOperationException Held()=>new("The original local MailV1 outcome is unavailable.");
    private void RequireActual(bool transaction=true)
    {
        original.RequireOriginal(transaction);
        if(close is not null || !ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources,physical))throw Held();
        FreshProfilePhysicalClaim.RequirePrivateDirectory(directory);
    }
    internal async Task BeginAsync(SupportedRestoreMailAssetIntent actualIntent,ISecretStore actualSecrets,CancellationToken token)
    {
        RequireActual();if(intent is not null || !ReferenceEquals(actualIntent,plannedIntent) || actualIntent.Binding!=binding)throw Held();
        for(var i=0;i<custody.Length;i++)RequireAbsent(Path.Combine(directory,Leaf(binding.MainAttemptId,i,binding.Records)));
        receiver=CreateKeyReceiver(actualSecrets,binding.KeyConfiguration,physical!,ReserveKey,RecordBody,RecordRetirement);
        await receiver.ProduceAsync(token).ConfigureAwait(false);RequireActual();
        key=DecodeActualKey(receiver.Bytes);intent=actualIntent;wires[0]=MailAssetRestoreOutcomeCodec.Encode(actualIntent);
        intentSha=await PublishAsync(0,token).ConfigureAwait(false);lastAck=intentSha;
        RetainPrefixObservation();
        PrepareRollback(); // real rollback can occur before the first file publication
    }
    private LivePublicationCell RequireWriterBinding(int index,SqliteLocalMailStore.SelectedStagingWriter actualWriter)
    {
        RequireActual();if(intent is null || index<0 || index>=binding.Records)throw Held();
        var record=intent.Records[index];var live=livePublications[index];
        original.RequirePublishedWriter(index,actualWriter);
        if(!ReferenceEquals(live.Record,record) || actualWriter.RestoreFinalKey!=record.FinalKey ||
            actualWriter.RestoreStageKey!=record.StageKey || actualWriter.RestorePublicationToken!=record.PublicationToken ||
            actualWriter.RestoreKeyConfiguration!=binding.KeyConfiguration)throw Held();
        return live;
    }
    private void RequireIssuedLiveCell(LivePublicationCell exactCell,SqliteLocalMailStore.SelectedStagingWriter actualWriter,
        ProfileManagedBlobStagingWrite exactNative)
    {
        var issued=RequireWriterBinding(exactCell.Record.Index,actualWriter);
        if(!ReferenceEquals(issued,exactCell) || !ReferenceEquals(actualWriter.RestoreNativePublisher,exactNative) ||
            exactNative.NativeObservationKind!=binding.NativeObservationKind)throw Held();
    }
    internal void BindLivePublication(int index,SqliteLocalMailStore.SelectedStagingWriter actualWriter)
    {
        if(index<0 || index>=livePublications.Length)throw Held();
        actualWriter.BindRestoreLivePublication(livePublications[index]); // Before the native Create factory.
    }
    internal void RequirePublicationPrepared(int index,SqliteLocalMailStore.SelectedStagingWriter actualWriter)
    {
        var live=RequireWriterBinding(index,actualWriter);var record=live.Record;
        if(!live.IsBoundTo(actualWriter,actualWriter.RestoreNativePublisher) ||
            actualWriter.RestoreContent.PlaintextLength!=record.PlaintextLength ||
            actualWriter.RestoreContent.Sha256Hash!=record.PlaintextSha256)throw Held();
    }
    internal async Task AcknowledgePublishedAsync(int index,SqliteLocalMailStore.SelectedStagingWriter actualWriter,CancellationToken token)
    {
        RequirePublicationPrepared(index,actualWriter);
        if(intentSha is null || acknowledgedRecords[index] || ackCount>=binding.Records)throw Held();
        var live=livePublications[index];
        if(!live.KnownPublished || !live.NativeObservationKnown || !live.NativeObservationDigestKnown)throw Held();
        var receipt=binding.NativeObservationKind==SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId
            ?new SupportedRestoreMailAssetFileAck(binding,ackCount,index,intentSha,lastAck,0,0,0,0,0,0,
                Convert.ToHexStringLower(live.DigestBytes)){WindowsObservation=MailAssetRestoreOutcomeCodec.ReadWindowsObservation(live.NativeBytes)}
            :new SupportedRestoreMailAssetFileAck(binding,ackCount,index,intentSha,lastAck,
                BinaryPrimitives.ReadUInt64LittleEndian(live.NativeBytes.Slice(0,8)),BinaryPrimitives.ReadUInt64LittleEndian(live.NativeBytes.Slice(8,8)),
                BinaryPrimitives.ReadUInt64LittleEndian(live.NativeBytes.Slice(16,8)),BinaryPrimitives.ReadUInt64LittleEndian(live.NativeBytes.Slice(24,8)),
                BinaryPrimitives.ReadUInt64LittleEndian(live.NativeBytes.Slice(32,8)),BinaryPrimitives.ReadUInt64LittleEndian(live.NativeBytes.Slice(40,8)),
                Convert.ToHexStringLower(live.DigestBytes));
        wires[ackCount+1]=MailAssetRestoreOutcomeCodec.Encode(receipt);
        lastAck=await PublishAsync(ackCount+1,token).ConfigureAwait(false);
        fileAcks[ackCount]=receipt;acknowledgedRecords[index]=true;ackCount++;RetainPrefixObservation();PrepareRollback();
    }
    internal async Task PreparePrecommitAsync(IReadOnlyList<SupportedRestoreMailAssetMainRow> actualRows,CancellationToken token)
    {
        RequireActual();if(intentSha is null || ackCount!=binding.Records || precommit is not null)throw Held();
        precommit=new(binding,intentSha,lastAck,actualRows);
        var slot=binding.Records+1;wires[slot]=MailAssetRestoreOutcomeCodec.Encode(precommit);
        precommitSha=await PublishAsync(slot,token).ConfigureAwait(false);
        RetainPrefixObservation();PrepareRollback();
        // The committed terminal DTO/wire is retained before the actual commit.
        terminal=new(binding,SupportedRestoreMailAssetMainFact.CommitReturned,intentSha,ackCount,lastAck,precommitSha);
        ReplaceTerminal(MailAssetRestoreOutcomeCodec.Encode(terminal));
    }
    private byte[]? rollbackWire;
    private SupportedRestoreMailAssetMainTerminal? rollbackTerminal;
    private void PrepareRollback()
    {
        rollbackTerminal=new(binding,SupportedRestoreMailAssetMainFact.RollbackReturned,intentSha!,ackCount,lastAck,precommitSha);
        var next=MailAssetRestoreOutcomeCodec.Encode(rollbackTerminal);
        if(rollbackWire is { } old)CryptographicOperations.ZeroMemory(old);rollbackWire=next;
    }
    private void ReplaceTerminal(byte[] bytes)
    {var slot=binding.Records+2;if(wires[slot] is { } old)CryptographicOperations.ZeroMemory(old);wires[slot]=bytes;}
    internal async Task PublishTerminalAsync(CancellationToken token)
    {
        RequireActual(false);var fact=original.LiveFact;
        if(fact==SupportedRestoreMailAssetMainFact.RollbackReturned)
        {if(rollbackWire is null || rollbackTerminal is null)throw Held();terminal=rollbackTerminal;ReplaceTerminal(rollbackWire);rollbackWire=null;}
        else if(fact!=SupportedRestoreMailAssetMainFact.CommitReturned || terminal?.Fact!=fact || precommitSha is null)throw Held();
        if(terminal is null || terminal.AcknowledgedRecords!=ackCount || terminal.FinalAckSha256!=lastAck || terminal.PrecommitSha256!=precommitSha)throw Held();
        for(var i=ackCount;i<binding.Records;i++)if(wires[i+1] is not null)throw Held();
        terminalAcknowledged=new(original.LiveFact,SupportedRestoreMailAssetAcknowledgement.Acknowledged,prefix.Intent,prefix.FileAcks,
            prefix.Precommit,terminal,"Unobserved",false){LiveFilePublications=liveView};
        await PublishAsync(binding.Records+2,token,false).ConfigureAwait(false);
        Volatile.Write(ref durableAck,1);
    }
    private void RetainPrefixObservation()
    {
        var receipts=Array.AsReadOnly(fileAcks.Take(ackCount).Select(x=>x!).ToArray());
        var observedIntent=intentSha is null?null:intent;var observedPrecommit=precommitSha is null?null:precommit;
        prefix=new(SupportedRestoreMailAssetMainFact.Unobserved,SupportedRestoreMailAssetAcknowledgement.Unknown,
            observedIntent,receipts,observedPrecommit,null,"Unobserved",false){LiveFilePublications=liveView};
        commitUnknown=prefix with{LiveMainFact=SupportedRestoreMailAssetMainFact.CommitReturned};
        rollbackUnknown=prefix with{LiveMainFact=SupportedRestoreMailAssetMainFact.RollbackReturned};
        rollbackUnconfirmed=prefix with{RollbackUnconfirmed=true};
    }
    private SupportedRestoreMailAssetOutcomeObservation CurrentObservation => Volatile.Read(ref durableAck)==1?terminalAcknowledged!:
        original.LiveFact==SupportedRestoreMailAssetMainFact.CommitReturned?commitUnknown:
        original.LiveFact==SupportedRestoreMailAssetMainFact.RollbackReturned?rollbackUnknown:
        original.RollbackUnconfirmed?rollbackUnconfirmed:prefix;
    internal SupportedRestoreMailAssetOutcomeObservation Observation=>close?.IsCompletedSuccessfully==true?closedObservation!:CurrentObservation;
    private async Task<string> PublishAsync(int slot,CancellationToken token,bool transaction=true)
    {
        RequireActual(transaction);var bytes=wires[slot]??throw Held();var path=Path.Combine(directory,Leaf(binding.MainAttemptId,slot,binding.Records));
        if(attemptedRoles[slot])throw Held();attemptedRoles[slot]=true;
        AuthenticatedBlobWriteResult published;
        using(var content=ProfilePhysicalResourceScope<MemoryStream>.Create(()=>new MemoryStream(bytes,false),physical))
        {
            try{published=await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(path,content.Value,key!,Aad(binding,slot),token,
                    overwrite:false,restoreCustody:custody[slot]).ConfigureAwait(false);}
            catch(Exception error){RecordBody(custody[slot].BodyFailure??error);content.RecordBodyFailure(error);throw;}
        }
        RequireActual(transaction);FreshProfilePhysicalClaim.RequirePrivateFile(path);
        readback=await AuthenticatedBlobFileCodec.ReadAsync(path,key!,Aad(binding,slot),token,Maximum(slot,binding.Records,binding.MaximumIntentBytes,binding.MaximumMainImageBytes),requireCurrentFormat:true).ConfigureAwait(false);
        try{if(published.PlaintextLength!=bytes.Length || !bytes.AsSpan().SequenceEqual(readback))throw Held();}
        finally{CryptographicOperations.ZeroMemory(readback);readback=null;}
        RequireActual(transaction);return published.Sha256Hash;
    }
    private void ReserveKey(long bytes,int references)
    {var charge=checked(bytes+(long)references*IntPtr.Size);if(charge<0 || charge>keyRemaining)throw Held();keyRemaining-=charge;}
    internal static ProfileSecretRead.MutableKeyReceiver CreateKeyReceiver(ISecretStore secrets,string actualName,
        ProfilePhysicalResourceLoan loan,Action<long,int> reserve,Action<Exception> body,Action<Exception> retirement)=>
        new(secrets,actualName,new PlatformHistoricalKeyInputBudget(secrets,actualName,reserve),loan,reserve,body,retirement,44);
    internal static byte[] DecodeActualKey(byte[] encoded)
    {
        var key=new byte[32];Span<byte> canonical=stackalloc byte[44];
        try
        {if(encoded.Length!=44 || Base64.DecodeFromUtf8(encoded,key,out var consumed,out var written)!=OperationStatus.Done || consumed!=44 || written!=32 ||
             Base64.EncodeToUtf8(key,canonical,out consumed,out written)!=OperationStatus.Done || consumed!=32 || written!=44 || !encoded.AsSpan().SequenceEqual(canonical))throw Held();return key;}
        catch{CryptographicOperations.ZeroMemory(key);throw;}
        finally{CryptographicOperations.ZeroMemory(canonical);}
    }
    internal static string Hash(byte[] bytes,ProfilePhysicalResourceLoan loan)=>SupportedRestoreTaskOutcomeResource.HashOwnedBytes(bytes,loan);
    internal static int Maximum(int slot,int records,int intentBytes,int imageBytes)=>slot==0?intentBytes:
        slot==records+1?imageBytes:slot==records+2?MailAssetRestoreOutcomeCodec.MaximumTerminalBytes:MailAssetRestoreOutcomeCodec.MaximumAckBytes;
    internal static string Leaf(string attempt,int slot,int records)=>"mail-assets."+attempt+"."+(slot==0?"intent":
        slot==records+1?"precommit":slot==records+2?"terminal":"file-"+(slot-1).ToString(System.Globalization.CultureInfo.InvariantCulture))+".v1.blob";
    internal static string Aad(SupportedRestoreMailAssetOutcomeBinding b,int slot)=>Aad(b.InstallationId,b.ProfileId,b.TargetEpoch,b.MainAttemptId,slot);
    internal static string Aad(string installation,string profile,string epoch,string attempt,int slot)=>
        "tapal.mail-asset-outcome/version1/"+slot.ToString(System.Globalization.CultureInfo.InvariantCulture)+"/"+installation+"/"+profile+"/"+epoch+"/"+attempt;
    internal static bool Present(string path)
    {
        try{var attributes=File.GetAttributes(path);if((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0 || new FileInfo(path).LinkTarget is not null)throw Held();FreshProfilePhysicalClaim.RequirePrivateFile(path);return true;}
        catch(FileNotFoundException){return false;}
    }
    private static void RequireAbsent(string path){if(Present(path))throw Held();}
    internal void RecordBody(Exception error)=>bodyFailure??=error;
    private void RecordRetirement(Exception error){retirementFailure??=error;physical?.RecordRetirementFailure(error);}
    public ValueTask DisposeAsync(){lock(closeGate)return new(close??=CloseAsync());}
    private async Task CloseAsync()
    {
        // Main's producer has settled before Root invokes this cached close.
        // Provider close precedes every dependent Data key/wire clear.
        foreach(var retained in custody){retained.RetainUnknown();retirementFailure??=retained.CleanupFailure;bodyFailure??=retained.BodyFailure;}
        retirementFailure??=physical?.FirstRetirementFailure;
        if(retirementFailure is { } unsettled)ExceptionDispatchInfo.Capture(unsettled).Throw();
        if(receiver is { } actual)try{await actual.DisposeAsync().ConfigureAwait(false);}catch(Exception error){RecordRetirement(error);}
        if(receiver is { HasProviderOperation:true,ProviderRetired:false })throw retirementFailure??Held();
        if(key is { } k){CryptographicOperations.ZeroMemory(k);key=null;}
        if(readback is { } raw){CryptographicOperations.ZeroMemory(raw);readback=null;}
        for(var i=0;i<wires.Length;i++)if(wires[i] is { } wire){CryptographicOperations.ZeroMemory(wire);wires[i]=null;}
        if(rollbackWire is { } rollback){CryptographicOperations.ZeroMemory(rollback);rollbackWire=null;}
        foreach(var retained in custody){retained.RetainUnknown();retirementFailure??=retained.CleanupFailure;bodyFailure??=retained.BodyFailure;}
        if(retirementFailure is { } real)ExceptionDispatchInfo.Capture(real).Throw();
        closedObservation=CurrentObservation with{OutcomeResourceSettlementKnown=true};
    }
}
