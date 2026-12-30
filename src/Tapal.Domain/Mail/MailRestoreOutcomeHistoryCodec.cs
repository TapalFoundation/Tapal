// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Mail;

// Pure projected TPMH0001 through TPMH0009 syntax, bound to the original source catalogue. Transport authentication remains the genuine
// retained pack/input owner's work; decoding issues no local read or writer.
public static class MailRestoreOutcomeHistoryCodec
{
    private static readonly UTF8Encoding utf8 = new(false,true);
    private static InvalidDataException Invalid()=>new("The projected Mail history is outside its closed grammar.");
    private static void Need(bool value){if(!value)throw Invalid();}
    private static bool Hex(string? value,int n)=>MailAssetRestoreOutcomeCodec.Hex(value,n);
    public static ProfileTransferMailOutcomeOmissionReason? Omission(int table,int column)=> (table,column) switch
    {
        (1,5) or (3,22) or (6,1) or (7,1)=>ProfileTransferMailOutcomeOmissionReason.Authority,
        (3,13) or (4,5) or (5,6)=>ProfileTransferMailOutcomeOmissionReason.PrivatePath,
        (3,21)=>ProfileTransferMailOutcomeOmissionReason.Diagnostic,_=>null
    };
    public static int Columns(int table)=>table switch{1=>6,2=>7,3=>23,4=>6,5=>10,6 or 7=>2,_=>throw Invalid()};
    public static ProfileTransferMailOutcomeHistoryData Project(SupportedRestoreMailAssetIntent intent,
        IReadOnlyList<ProfileTransferMailOutcomeHistoryRole> roles,IReadOnlyList<SupportedRestoreMailAssetFileAck> acks,
        SupportedRestoreMailAssetMainPrecommit? precommit,SupportedRestoreMailAssetMainTerminal? terminal)
    {
        var b=intent.Binding;var binding=new ProfileTransferMailOutcomeHistoryBinding(b.InstallationId,b.ProfileId,
            b.CreationAttemptId,b.TargetEpoch,b.MainAttemptId,b.FenceSha256,b.SourceEpoch,b.ManifestSha256,
            b.SourceCatalog,b.ManifestItems,b.ExpectedMappings,b.QuarantineItems,b.Records,b.MaximumIntentBytes,b.MaximumMainImageBytes,7){NativeObservationKind=b.NativeObservationKind};
        var records=new ProfileTransferMailOutcomeHistoryRecord[intent.Records.Count];
        for(var i=0;i<records.Length;i++)
        {var r=intent.Records[i];records[i]=new(r.Index,r.ManifestOrdinal,r.ItemId,r.PayloadGroup,r.OperationNamespace,r.RecordOrdinal,
            r.Root,r.Type,r.Disposition,r.Schema,r.PlaintextLength,r.PlaintextSha256,r.PublicationToken);}
        var files=new ProfileTransferMailOutcomeHistoryAck[acks.Count];
        for(var i=0;i<files.Length;i++)
        {var a=acks[i];Need(a.Binding==b);files[i]=new(a.AcknowledgementOrdinal,a.RecordIndex,a.IntentSha256,a.PreviousAckSha256,
            a.Device,a.Inode,a.Owner,a.Mode,a.Volume0,a.Volume1,a.NativeObservationSha256){WindowsObservation=a.WindowsObservation};}
        ProfileTransferMailOutcomeHistoryPrecommit? image=null;
        if(precommit is { } p)
        {
            Need(p.Binding==b);var rows=new ProfileTransferMailOutcomeHistoryRow[p.Rows.Count];
            for(var i=0;i<rows.Length;i++)
            {
                var r=p.Rows[i];Need(r.Fields.Count==Columns(r.Table));var cells=new ProfileTransferMailOutcomeHistoryCell[r.Fields.Count];
                for(var j=0;j<cells.Length;j++)
                {var c=r.Fields[j];var omitted=Omission(r.Table,j);cells[j]=omitted is { } reason?
                    new(c.Kind,ProfileTransferMailOutcomeProjectedCellKind.Omitted,null,0,reason):
                    new(c.Kind,(ProfileTransferMailOutcomeProjectedCellKind)c.Kind,c.Text,c.Integer,null);}
                rows[i]=new(r.Table,r.Key,Array.AsReadOnly(cells));
            }
            image=new(p.IntentSha256,p.FinalAckSha256,Array.AsReadOnly(rows));
        }
        ProfileTransferMailOutcomeHistoryTerminal? end=null;
        if(terminal is { } t){Need(t.Binding==b);end=new(t.Fact,t.IntentSha256,t.AcknowledgedRecords,t.FinalAckSha256,t.PrecommitSha256);}
        // Uses/targets borrow the same local model until complete output/child
        // settlement. The source severs every alias before serial reuse.
        return new(binding,Array.AsReadOnly(records),intent.Uses,intent.TargetRows,roles,Array.AsReadOnly(files),image,end);
    }
    public static int Measure(ProfileTransferMailOutcomeHistoryData value,ProfileTransferMailOutcomeHistoryBudget policy)
    {
        var credits=policy.RequireFiniteCredits();Validate(value,policy);
        var w=new Writer(null,checked((int)credits.PortableBytesPerAttempt));Write(w,value,0);
        return w.Offset;
    }
    public static byte[] Encode(ProfileTransferMailOutcomeHistoryData value,ProfileTransferMailOutcomeHistoryBudget policy)
    {
        var count=Measure(value,policy);var bytes=new byte[count];
        try{var w=new Writer(bytes,count);Write(w,value,count);Need(w.Offset==count);return bytes;}
        catch{CryptographicOperations.ZeroMemory(bytes);throw;}
    }
    private static void Validate(ProfileTransferMailOutcomeHistoryData v,ProfileTransferMailOutcomeHistoryBudget p)
    {
        var b=v.Binding;
        Need(Hex(b.InstallationId,32)&&Hex(b.ProfileId,64)&&Hex(b.CreationAttemptId,32)&&Hex(b.TargetEpoch,32)&&
            Hex(b.MainAttemptId,32)&&Hex(b.SourceEpoch,32)&&b.SourceEpoch!=b.TargetEpoch&&Hex(b.FenceSha256,64)&&
            Hex(b.ManifestSha256,64)&&Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(b.SourceCatalog)&&b.ManifestItems is >=1 and <=ProfileTransferEnvelopeLimits.MaximumItems&&b.ExpectedMappings>=0&&
            b.Records>=1&&b.Records<=p.MaximumRecords&&b.QuarantineItems>=0&&b.QuarantineItems<=129-b.Records&&
            b.MaximumIntentBytes>=4096&&b.MaximumIntentBytes<=p.MaximumIntentBytes&&
            b.MaximumMainImageBytes>=4096&&b.MaximumMainImageBytes<=p.MaximumMainImageBytes&&b.OmissionBitmap==7);
        _=MailAssetRestoreOutcomeCodec.NativeFormatVersion(b.NativeObservationKind,b.SourceCatalog,b.ManifestItems);
        Need(v.Records.Count==b.Records&&v.Uses.Count>=1&&v.Uses.Count<=p.MaximumUses&&
            v.TargetRows.Count>=1&&v.TargetRows.Count<=p.MaximumTargetRows&&v.Roles.Count==b.Records+3&&v.FileAcks.Count<=b.Records);
        long intentText=0,imageText=0;
        void Text(string? text,ref long used,long ceiling)
        {Need(text is not null);used=checked(used+utf8.GetByteCount(text!));Need(used<=ceiling);}
        for(var i=0;i<v.Records.Count;i++)
        {
            var r=v.Records[i];Need(r.Index==i&&r.ManifestOrdinal>=0&&r.ManifestOrdinal<b.ManifestItems&&Hex(r.ItemId,64)&&
                Hex(r.OperationNamespace,64)&&r.RecordOrdinal>=0&&r.Root==1&&(r.Type is 1 or 2)&&r.Disposition==1&&
                r.Schema==1&&r.PlaintextLength>=0&&r.PlaintextLength<=ProfileTransferEnvelopeLimits.MaximumPayloadBytes&&
                Hex(r.PlaintextSha256,64)&&Hex(r.PublicationToken,32));
            for(var j=0;j<i;j++)Need(v.Records[j].PublicationToken!=r.PublicationToken&&
                !(v.Records[j].ItemId==r.ItemId&&v.Records[j].RecordOrdinal==r.RecordOrdinal));
            string? message=null;var used=false;
            foreach(var u in v.Uses)if(u.RecordIndex==i){Need(message is null||message==u.TargetMessageId);message=u.TargetMessageId;used=true;}
            Need(used);Text(r.ItemId,ref intentText,b.MaximumIntentBytes);Text(r.OperationNamespace,ref intentText,b.MaximumIntentBytes);
            Text(r.PlaintextSha256,ref intentText,b.MaximumIntentBytes);Text(r.PublicationToken,ref intentText,b.MaximumIntentBytes);
        }
        for(var i=0;i<v.TargetRows.Count;i++)
        {
            var t=v.TargetRows[i];Need((t.Kind is SupportedRestoreMailAssetTargetKind.Account or SupportedRestoreMailAssetTargetKind.Folder or SupportedRestoreMailAssetTargetKind.Message)&&
                Hex(t.Id,32)&&t.Parts>=0&&t.Attachments>=0&&t.Parts<=p.MaximumUses-t.Attachments);
            for(var j=0;j<i;j++)Need(v.TargetRows[j].Id!=t.Id);
            if(i>0){var prior=v.TargetRows[i-1];Need((int)prior.Kind<(int)t.Kind||prior.Kind==t.Kind&&StringComparer.Ordinal.Compare(prior.Id,t.Id)<0);}
            if(t.Kind==SupportedRestoreMailAssetTargetKind.Account)Need(t.ParentId is null&&t.Parts==0&&t.Attachments==0);
            else
            {Need(Hex(t.ParentId,32));var kind=t.Kind==SupportedRestoreMailAssetTargetKind.Folder?SupportedRestoreMailAssetTargetKind.Account:SupportedRestoreMailAssetTargetKind.Folder;
             Need(v.TargetRows.Any(x=>x.Kind==kind&&x.Id==t.ParentId));if(t.Kind==SupportedRestoreMailAssetTargetKind.Folder)Need(t.Parts==0&&t.Attachments==0);}
            Text(t.Id,ref intentText,b.MaximumIntentBytes);if(t.ParentId is not null)Text(t.ParentId,ref intentText,b.MaximumIntentBytes);
        }
        for(var useIndex=0;useIndex<v.Uses.Count;useIndex++)
        {
            var u=v.Uses[useIndex];
            Need((u.SourceAttachmentId is null)==(u.TargetAttachmentId is null));
            for(var j=0;j<useIndex;j++)Need(u.TargetAttachmentId is null||v.Uses[j].TargetAttachmentId!=u.TargetAttachmentId);
            Need(u.RecordIndex>=0&&u.RecordIndex<b.Records&&u.Page>=0&&u.Row>=0&&u.NamespaceOrdinal>0&&u.AliasOrdinal>0&&
                Hex(u.SourceSchema,64)&&Hex(u.TargetAccountId,32)&&Hex(u.TargetFolderId,32)&&Hex(u.TargetMessageId,32)&&
                (u.TargetAttachmentId is null||Hex(u.TargetAttachmentId,32)));
            Need(v.TargetRows.Any(t=>t.Kind==SupportedRestoreMailAssetTargetKind.Account&&t.Id==u.TargetAccountId)&&
                v.TargetRows.Any(t=>t.Kind==SupportedRestoreMailAssetTargetKind.Folder&&t.Id==u.TargetFolderId&&t.ParentId==u.TargetAccountId)&&
                v.TargetRows.Any(t=>t.Kind==SupportedRestoreMailAssetTargetKind.Message&&t.Id==u.TargetMessageId&&t.ParentId==u.TargetFolderId));
            Text(u.SourceSchema,ref intentText,b.MaximumIntentBytes);Text(u.SourceAccountId,ref intentText,b.MaximumIntentBytes);
            Text(u.SourceFolderId,ref intentText,b.MaximumIntentBytes);Text(u.SourceMessageId,ref intentText,b.MaximumIntentBytes);
            Text(u.TargetAccountId,ref intentText,b.MaximumIntentBytes);Text(u.TargetFolderId,ref intentText,b.MaximumIntentBytes);Text(u.TargetMessageId,ref intentText,b.MaximumIntentBytes);
            if(u.SourceAttachmentId is not null)Text(u.SourceAttachmentId,ref intentText,b.MaximumIntentBytes);
            if(u.TargetAttachmentId is not null)Text(u.TargetAttachmentId,ref intentText,b.MaximumIntentBytes);
        }
        // Minimum original local wire size, independent of the projected Z.
        // Omitted key/path/authority values are never reconstructed or assumed
        // empty. Their known grammar framing/minimum size still consumes I/P.
        // Original KeyConfiguration is nonblank: at least one strict UTF8 byte.
        const long localBindingMinimum=5+352+8*8+7*8+8+1;
        long intentMinimum=checked(localBindingMinimum+3*8);
        foreach(var record in v.Records)
        {
            var stageLength=utf8.GetByteCount(".staging/generic-publication-")+32+utf8.GetByteCount(".capture");
            var finalLength=record.Type==2?utf8.GetByteCount("raw/generic-raw-")+32+utf8.GetByteCount(".eml"):
                utf8.GetByteCount("attachments/generic-attachment-")+32+utf8.GetByteCount("/content.blob");
            intentMinimum=checked(intentMinimum+9*8+6*8+64+64+64+32+stageLength+finalLength);
        }
        foreach(var use in v.Uses)
        {
            intentMinimum=checked(intentMinimum+11*8+7*8+2*8+utf8.GetByteCount(use.SourceSchema)+
                utf8.GetByteCount(use.SourceAccountId)+utf8.GetByteCount(use.SourceFolderId)+utf8.GetByteCount(use.SourceMessageId)+
                utf8.GetByteCount(use.TargetAccountId)+utf8.GetByteCount(use.TargetFolderId)+utf8.GetByteCount(use.TargetMessageId));
            if(use.SourceAttachmentId is not null)intentMinimum=checked(intentMinimum+8+utf8.GetByteCount(use.SourceAttachmentId));
            if(use.TargetAttachmentId is not null)intentMinimum=checked(intentMinimum+8+utf8.GetByteCount(use.TargetAttachmentId));
        }
        foreach(var target in v.TargetRows)
        {intentMinimum=checked(intentMinimum+3*8+8+utf8.GetByteCount(target.Id)+8);
         if(target.ParentId is not null)intentMinimum=checked(intentMinimum+8+utf8.GetByteCount(target.ParentId));}
        Need(intentMinimum<=b.MaximumIntentBytes);
        for(var i=0;i<v.Roles.Count;i++)
        {
            var r=v.Roles[i];Need(r.Slot==i&&(r.Presence is ProfileTransferMailOutcomeRolePresence.Unobserved or ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent or ProfileTransferMailOutcomeRolePresence.ObservedMissing));
            if(r.Presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent)
            {var max=i==0?b.MaximumIntentBytes:i==b.Records+1?b.MaximumMainImageBytes:8192;
             Need(r.LocalWireLength>=0&&r.LocalWireLength<=max&&Hex(r.LocalWireSha256,64));}
            else Need(r.LocalWireLength is null&&r.LocalWireSha256 is null);
        }
        Need(v.Roles[0].Presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent&&v.Roles[0].LocalWireLength>=intentMinimum);var intent=v.Roles[0].LocalWireSha256!;var previous=intent;
        Span<byte> native=stackalloc byte[48];Span<byte> digest=stackalloc byte[32];
        for(var i=0;i<v.FileAcks.Count;i++)
        {
            var a=v.FileAcks[i];Need(a.AcknowledgementOrdinal==i&&a.RecordIndex>=0&&a.RecordIndex<b.Records&&a.IntentSha256==intent&&a.PreviousAckSha256==previous&&Hex(a.NativeObservationSha256,64));
            for(var j=0;j<i;j++)Need(v.FileAcks[j].RecordIndex!=a.RecordIndex);
            var role=v.Roles[a.AcknowledgementOrdinal+1];Need(role.Presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent&&role.LocalWireLength>=localBindingMinimum+2*8+3*(8+64)+6*8);previous=role.LocalWireSha256!;
            MailAssetRestoreOutcomeCodec.CopyNativeObservation(b.NativeObservationKind,a.Device,a.Inode,a.Owner,a.Mode,
                a.Volume0,a.Volume1,a.WindowsObservation,native);
            MailAssetRestoreOutcomeCodec.CopyNativeObservationDigest(native,digest);Need(Convert.ToHexStringLower(digest)==a.NativeObservationSha256);
        }
        for(var i=0;i<b.Records;i++)Need((v.Roles[i+1].Presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent)==v.FileAcks.Any(a=>a.AcknowledgementOrdinal==i));
        Need((v.Precommit is not null)==(v.Roles[b.Records+1].Presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent));
        if(v.Precommit is { } image)
        {
            Need(v.FileAcks.Count==b.Records&&image.IntentSha256==intent&&image.FinalAckSha256==previous&&image.Rows.Count>=1&&image.Rows.Count<=p.MaximumMainRows);
            long imageMinimum=checked(localBindingMinimum+2*(8+64)+8);
            foreach(var row in image.Rows)
            {
                imageMinimum=checked(imageMinimum+3*8+utf8.GetByteCount(row.Key));
                Need(row.Cells.Count==Columns(row.Table));Text(row.Key,ref imageText,b.MaximumMainImageBytes);
                for(var i=0;i<row.Cells.Count;i++)
                {
                    var c=row.Cells[i];Need((int)c.OriginalKind is >=0 and <=2);
                    imageMinimum=checked(imageMinimum+8+(c.OriginalKind==SupportedRestoreMailAssetCellKind.Integer?8:c.OriginalKind==SupportedRestoreMailAssetCellKind.Text?8:0));
                    var omitted=Omission(row.Table,i);
                    if(omitted is { } reason)Need(c.ProjectedKind==ProfileTransferMailOutcomeProjectedCellKind.Omitted&&c.OmissionReason==reason&&c.Text is null&&c.Integer==0);
                    else
                    {Need((int)c.ProjectedKind==(int)c.OriginalKind&&c.OmissionReason is null);
                     if(c.ProjectedKind==ProfileTransferMailOutcomeProjectedCellKind.Text){Need(c.Integer==0);Text(c.Text,ref imageText,b.MaximumMainImageBytes);imageMinimum=checked(imageMinimum+utf8.GetByteCount(c.Text!));}
                     else Need(c.Text is null&&(c.ProjectedKind==ProfileTransferMailOutcomeProjectedCellKind.Integer||c.Integer==0));}
                }
            }
            Need(imageMinimum<=b.MaximumMainImageBytes&&imageMinimum<=v.Roles[b.Records+1].LocalWireLength);
        }
        Need((v.Terminal is not null)==(v.Roles[b.Records+2].Presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent));
        if(v.Terminal is { } end)
        {
            Need((end.Fact is SupportedRestoreMailAssetMainFact.CommitReturned or SupportedRestoreMailAssetMainFact.RollbackReturned)&&
                end.IntentSha256==intent&&end.AcknowledgedRecords==v.FileAcks.Count&&end.FinalAckSha256==previous&&
                end.PrecommitSha256==v.Roles[b.Records+1].LocalWireSha256);
            Need(v.Roles[b.Records+2].LocalWireLength>=localBindingMinimum+2*8+2*(8+64)+8+(end.PrecommitSha256 is null?0:8+64));
            if(end.Fact==SupportedRestoreMailAssetMainFact.CommitReturned)Need(v.Precommit is not null&&v.FileAcks.Count==b.Records);
        }
    }
    private static void Write(Writer w,ProfileTransferMailOutcomeHistoryData v,long encoded)
    {
        var b=v.Binding;w.Magic(b.NativeObservationKind,b.SourceCatalog,b.ManifestItems);w.Text(b.InstallationId);w.Text(b.ProfileId);w.Text(b.CreationAttemptId);w.Text(b.TargetEpoch);w.Text(b.MainAttemptId);
        w.Text(b.FenceSha256);w.Text(b.SourceEpoch);w.Text(b.ManifestSha256);w.Number(b.SourceCatalog);w.Number(b.ManifestItems);w.Number(b.ExpectedMappings);
        w.Number(b.QuarantineItems);w.Number(b.Records);w.Number(b.MaximumIntentBytes);w.Number(b.MaximumMainImageBytes);w.Unsigned(b.OmissionBitmap);
        w.Number(v.Records.Count);foreach(var r in v.Records)
        {w.Number(r.Index);w.Number(r.ManifestOrdinal);w.Text(r.ItemId);w.Number(r.PayloadGroup);w.Text(r.OperationNamespace);w.Number(r.RecordOrdinal);
         w.Number(r.Root);w.Number(r.Type);w.Number(r.Disposition);w.Number(r.Schema);w.Number(r.PlaintextLength);w.Text(r.PlaintextSha256);w.Text(r.PublicationToken);}
        w.Number(v.Uses.Count);foreach(var u in v.Uses)
        {w.Number(u.RecordIndex);w.Number(u.Source);w.Number(u.Group);w.Number(u.Table);w.Number(u.KnownTable);w.Number(u.Page);w.Number(u.Row);w.Number(u.SourceRowId);
         w.Text(u.SourceSchema);w.Number(u.Field);w.Number(u.NamespaceOrdinal);w.Number(u.AliasOrdinal);w.Text(u.SourceAccountId);w.Text(u.SourceFolderId);w.Text(u.SourceMessageId);
         w.Optional(u.SourceAttachmentId);w.Text(u.TargetAccountId);w.Text(u.TargetFolderId);w.Text(u.TargetMessageId);w.Optional(u.TargetAttachmentId);}
        w.Number(v.TargetRows.Count);foreach(var t in v.TargetRows){w.Number((int)t.Kind);w.Text(t.Id);w.Optional(t.ParentId);w.Number(t.Parts);w.Number(t.Attachments);}
        w.Number(v.Roles.Count);foreach(var r in v.Roles){w.Number(r.Slot);w.Number((int)r.Presence);if(r.Presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent){w.Number(r.LocalWireLength!.Value);w.Text(r.LocalWireSha256!);}}
        w.Number(v.FileAcks.Count);Span<byte> native=stackalloc byte[48];foreach(var a in v.FileAcks)
        {w.Number(a.AcknowledgementOrdinal);w.Number(a.RecordIndex);w.Text(a.IntentSha256);w.Text(a.PreviousAckSha256);
         MailAssetRestoreOutcomeCodec.CopyNativeObservation(b.NativeObservationKind,
             a.Device,a.Inode,a.Owner,a.Mode,a.Volume0,a.Volume1,a.WindowsObservation,native);
         for(var word=0;word<6;word++)w.Unsigned(BinaryPrimitives.ReadUInt64LittleEndian(native.Slice(word*8,8)));
         w.Text(a.NativeObservationSha256);}
        w.Number(v.Precommit is null?0:1);if(v.Precommit is { } image)
        {w.Text(image.IntentSha256);w.Text(image.FinalAckSha256);w.Number(image.Rows.Count);foreach(var row in image.Rows)
         {w.Number(row.Table);w.Text(row.Key);w.Number(row.Cells.Count);foreach(var c in row.Cells)
          {w.Number((int)c.OriginalKind);w.Number((int)c.ProjectedKind);if(c.ProjectedKind==ProfileTransferMailOutcomeProjectedCellKind.Text)w.Text(c.Text!);
           else if(c.ProjectedKind==ProfileTransferMailOutcomeProjectedCellKind.Integer)w.Number(c.Integer);
           else if(c.ProjectedKind==ProfileTransferMailOutcomeProjectedCellKind.Omitted)w.Number((int)c.OmissionReason!.Value);}}}
        w.Number(v.Terminal is null?0:1);if(v.Terminal is { } end)
        {w.Number((int)end.Fact);w.Text(end.IntentSha256);w.Number(end.AcknowledgedRecords);w.Text(end.FinalAckSha256);w.Optional(end.PrecommitSha256);}
        w.Number(1);w.Number(encoded);w.Number(v.Records.Count);w.Number(v.Uses.Count);w.Number(v.TargetRows.Count);w.Number(v.FileAcks.Count);
        w.Number(v.Precommit?.Rows.Count??0);w.Number((int)(v.Terminal?.Fact??SupportedRestoreMailAssetMainFact.Unobserved));
    }
    public static ProfileTransferMailOutcomeHistoryData Decode(byte[] bytes,ProfileTransferMailOutcomeHistoryBudget policy)
    {
        var credits=policy.RequireFiniteCredits();Need(bytes.Length<=credits.PortableBytesPerAttempt);var r=new Reader(bytes);var version=r.Magic();
        var b=new ProfileTransferMailOutcomeHistoryBinding(r.Text(32),r.Text(64),r.Text(32),r.Text(32),r.Text(32),r.Text(64),r.Text(32),r.Text(64),
            r.Int(),r.Int(),r.Number(),r.Int(),r.Int(),r.Int(),r.Int(),r.Unsigned())
            {NativeObservationKind=MailAssetRestoreOutcomeCodec.NativeKindForFormatVersion(version)};
        Need(MailAssetRestoreOutcomeCodec.NativeFormatVersion(b.NativeObservationKind,b.SourceCatalog,b.ManifestItems)==version);
        Need(b.Records>=1&&b.Records<=policy.MaximumRecords&&b.MaximumIntentBytes>=4096&&b.MaximumIntentBytes<=policy.MaximumIntentBytes&&
            b.MaximumMainImageBytes>=4096&&b.MaximumMainImageBytes<=policy.MaximumMainImageBytes);
        r.BeginTextBudget(b.MaximumIntentBytes);
        var records=new ProfileTransferMailOutcomeHistoryRecord[r.Count(b.Records)];Need(records.Length==b.Records);
        for(var i=0;i<records.Length;i++)records[i]=new(r.Int(),r.Int(),r.Text(64),r.UInt(),r.Text(64),r.Number(),r.Int(),r.Int(),r.Int(),r.Int(),r.Number(),r.Text(64),r.Text(32));
        var uses=new SupportedRestoreMailAssetUse[r.Count(policy.MaximumUses)];
        for(var i=0;i<uses.Length;i++)uses[i]=new(r.Int(),r.UShort(),r.UInt(),r.UShort(),r.UShort(),r.Number(),r.Number(),r.Number(),r.Text(64),r.Int(),r.UShort(),r.Number(),
            r.Text(b.MaximumIntentBytes),r.Text(b.MaximumIntentBytes),r.Text(b.MaximumIntentBytes),r.Optional(b.MaximumIntentBytes),r.Text(32),r.Text(32),r.Text(32),r.Optional(32));
        var targets=new SupportedRestoreMailAssetTargetRow[r.Count(policy.MaximumTargetRows)];
        for(var i=0;i<targets.Length;i++)targets[i]=new((SupportedRestoreMailAssetTargetKind)r.Int(),r.Text(32),r.Optional(32),r.Int(),r.Int());
        r.EndTextBudget();var roles=new ProfileTransferMailOutcomeHistoryRole[r.Count(b.Records+3)];Need(roles.Length==b.Records+3);
        for(var i=0;i<roles.Length;i++){var slot=r.Int();var presence=(ProfileTransferMailOutcomeRolePresence)r.Int();roles[i]=presence==ProfileTransferMailOutcomeRolePresence.AuthenticatedPresent?
            new(slot,presence,r.Number(),r.Text(64)):new(slot,presence,null,null);}
        var acks=new ProfileTransferMailOutcomeHistoryAck[r.Count(b.Records)];
        for(var i=0;i<acks.Length;i++)
        {
            var ordinal=r.Int();var record=r.Int();var intent=r.Text(64);var previous=r.Text(64);
            if(b.NativeObservationKind==SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId)
            {
                var windows=new SupportedRestoreMailAssetWindowsObservation(r.Unsigned(),r.Unsigned(),r.Unsigned(),
                    checked((long)r.Unsigned()),checked((uint)r.Unsigned()),checked((uint)r.Unsigned()));
                acks[i]=new(ordinal,record,intent,previous,0,0,0,0,0,0,r.Text(64)){WindowsObservation=windows};
            }
            else acks[i]=new(ordinal,record,intent,previous,r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Text(64));
        }
        ProfileTransferMailOutcomeHistoryPrecommit? image=null;
        if(r.Present())
        {
            var intent=r.Text(64);var final=r.Text(64);var rows=new ProfileTransferMailOutcomeHistoryRow[r.Count(policy.MaximumMainRows)];
            r.BeginTextBudget(b.MaximumMainImageBytes);
            for(var i=0;i<rows.Length;i++)
            {var table=r.Int();var key=r.Text(b.MaximumMainImageBytes);var count=r.Count(Columns(table));Need(count==Columns(table));var cells=new ProfileTransferMailOutcomeHistoryCell[count];
             for(var j=0;j<count;j++)
             {var original=(SupportedRestoreMailAssetCellKind)r.Int();var projected=(ProfileTransferMailOutcomeProjectedCellKind)r.Int();
              cells[j]=new(original,projected,projected==ProfileTransferMailOutcomeProjectedCellKind.Text?r.Text(b.MaximumMainImageBytes):null,
                  projected==ProfileTransferMailOutcomeProjectedCellKind.Integer?r.Number():0,
                  projected==ProfileTransferMailOutcomeProjectedCellKind.Omitted?(ProfileTransferMailOutcomeOmissionReason)r.Int():null);}
             rows[i]=new(table,key,Array.AsReadOnly(cells));}
            r.EndTextBudget();image=new(intent,final,Array.AsReadOnly(rows));
        }
        ProfileTransferMailOutcomeHistoryTerminal? end=null;
        if(r.Present())end=new((SupportedRestoreMailAssetMainFact)r.Int(),r.Text(64),r.Int(),r.Text(64),r.Optional(64));
        Need(r.Number()==1&&r.Number()==bytes.Length&&r.Number()==records.Length&&r.Number()==uses.Length&&r.Number()==targets.Length&&r.Number()==acks.Length&&
            r.Number()==(image?.Rows.Count??0)&&r.Number()==(int)(end?.Fact??SupportedRestoreMailAssetMainFact.Unobserved));r.End();
        var value=new ProfileTransferMailOutcomeHistoryData(b,Array.AsReadOnly(records),Array.AsReadOnly(uses),Array.AsReadOnly(targets),Array.AsReadOnly(roles),Array.AsReadOnly(acks),image,end);
        Validate(value,policy);Need(Measure(value,policy)==bytes.Length);return value;
    }
    // Separately selected TPMC0001 coverage content remains unchanged.
    public static int MeasureCoverage(ProfileTransferMailOutcomeBodyCoverageData value,ProfileTransferMailOutcomeHistoryBudget policy)
    {
        var credit=policy.RequireFiniteCredits().BodyCoverage??throw Invalid();ValidateCoverage(value,policy);
        var writer=new Writer(null,checked((int)credit.CoverageUpper));WriteCoverage(writer,value,0);return writer.Offset;
    }
    public static byte[] EncodeCoverage(ProfileTransferMailOutcomeBodyCoverageData value,ProfileTransferMailOutcomeHistoryBudget policy)
    {
        var length=MeasureCoverage(value,policy);Need(value.Summary.ExactEncodedLength==0||value.Summary.ExactEncodedLength==length);
        var output=new byte[length];try{var writer=new Writer(output,length);WriteCoverage(writer,value,length);Need(writer.Offset==length);return output;}
        catch{CryptographicOperations.ZeroMemory(output);throw;}
    }
    private static void ValidateCoverage(ProfileTransferMailOutcomeBodyCoverageData value,ProfileTransferMailOutcomeHistoryBudget policy)
    {
        ArgumentNullException.ThrowIfNull(value);var body=policy.BodyCoverage??throw Invalid();Need(Hex(value.HistoryPackItemId,64)&&Hex(value.HistoryPackNamespace,64));
        Need(value.Attempts.Count<=policy.MaximumAttempts);long declared=0,linked=0;long first=-1;uint group=0;
        for(var a=0;a<value.Attempts.Count;a++)
        {
            var attempt=value.Attempts[a];var target=attempt.HistoryTarget;CoverageTarget(target,true);
            Need(target.ManifestItemId==value.HistoryPackItemId&&target.OperationNamespace==value.HistoryPackNamespace&&target.RecordOrdinal==a);
            if(a==0){first=target.TargetOrdinal;group=target.PayloadGroup;}else Need(target.TargetOrdinal==checked(first+a)&&target.PayloadGroup==group);
            Need(attempt.Records.Count>=1&&attempt.Records.Count<=policy.MaximumRecords);
            declared=checked(declared+attempt.Records.Count);Need(declared<=body.MaximumExpectedRecords);
            for(var i=0;i<attempt.Records.Count;i++)
            {var link=attempt.Records[i];Need(link.RecordIndex==i);if(link.BodyTarget is { } actual)
             {CoverageTarget(actual,false);Need(link.ActualSourceFormat==2&&link.ActualSourceAuthenticated==1);linked=checked(linked+1);}
             else Need(link.ActualSourceFormat==0&&link.ActualSourceAuthenticated==0);}
        }
        var s=value.Summary;Need(s.ExactEncodedLength>=0&&s.DeclaredIntentRecords==declared&&s.LinkedIntentRecords==linked&&
            s.KnownDurableAckRecords>=0&&s.KnownDurableAckRecords<=declared&&s.LinkedKnownDurableAckRecords>=0&&
            s.LinkedKnownDurableAckRecords<=s.KnownDurableAckRecords&&s.LinkedKnownDurableAckRecords<=linked&&
            s.UnresolvedIntentRecords==declared-linked&&s.UnresolvedKnownDurableAckRecords==s.KnownDurableAckRecords-s.LinkedKnownDurableAckRecords&&
            s.BodyInventoryClosed&&s.BodyPackClosed&&s.BodyKeyAndCryptoRetired&&s.ReceiptKeyRetired&&
            s.CompleteKnownDurableAckBodyCoverage==(s.UnresolvedKnownDurableAckRecords==0)&&
            s.CompleteDeclaredIntentRecordBodyCoverage==(s.UnresolvedIntentRecords==0));
    }
    private static void CoverageTarget(ProfileTransferCapturePackTarget target,bool history)
    {
        Need(target.TargetOrdinal>=0&&target.PayloadGroup>0&&Hex(target.ManifestItemId,64)&&Hex(target.OperationNamespace,64)&&
            target.RecordOrdinal>=0&&target.PlaintextLength>=0&&target.PlaintextLength<=ProfileTransferEnvelopeLimits.MaximumPayloadBytes&&Hex(target.PlaintextSha256,64));
        Need(history?target.Root==ProfileTransferAssetRootKind.MailOutcomeHistory&&target.Type==ProfileTransferAssetType.MailOutcomeHistory&&
            target.Schema==1&&target.Disposition==ProfileTransferAssetReferenceDisposition.Historical:
            target.Root==ProfileTransferAssetRootKind.ManagedMailboxBlob&&target.Type is (ProfileTransferAssetType.Attachment or ProfileTransferAssetType.RawMime)&&
            target.Schema==1&&target.Disposition is (ProfileTransferAssetReferenceDisposition.Current or ProfileTransferAssetReferenceDisposition.Historical or
                ProfileTransferAssetReferenceDisposition.CurrentAndHistorical or ProfileTransferAssetReferenceDisposition.Unreferenced));
    }
    private static void WriteCoverageTarget(Writer w,ProfileTransferCapturePackTarget t)
    {w.Number(t.TargetOrdinal);w.Number(t.PayloadGroup);w.Text(t.ManifestItemId);w.Text(t.OperationNamespace);w.Number((int)t.Root);w.Number(t.RecordOrdinal);
     w.Number((int)t.Type);w.Number(t.Schema);w.Number(t.PlaintextLength);w.Text(t.PlaintextSha256);w.Number((int)t.Disposition);}
    private static void WriteCoverage(Writer w,ProfileTransferMailOutcomeBodyCoverageData value,long length)
    {
        w.CoverageMagic();w.Text(value.HistoryPackItemId);w.Text(value.HistoryPackNamespace);w.Number(value.Attempts.Count);
        foreach(var attempt in value.Attempts){WriteCoverageTarget(w,attempt.HistoryTarget);w.Number(attempt.Records.Count);
            foreach(var link in attempt.Records){w.Number(link.RecordIndex);w.Number(link.BodyTarget is null?0:1);if(link.BodyTarget is { } target)
                {WriteCoverageTarget(w,target);w.Number(link.ActualSourceFormat);w.Number(link.ActualSourceAuthenticated);}}}
        var s=value.Summary;w.Number(length);w.Number(s.DeclaredIntentRecords);w.Number(s.KnownDurableAckRecords);w.Number(s.LinkedIntentRecords);
        w.Number(s.LinkedKnownDurableAckRecords);w.Number(s.UnresolvedIntentRecords);w.Number(s.UnresolvedKnownDurableAckRecords);
        w.Number(s.BodyInventoryClosed?1:0);w.Number(s.BodyPackClosed?1:0);w.Number(s.BodyKeyAndCryptoRetired?1:0);w.Number(s.ReceiptKeyRetired?1:0);
        w.Number(s.CompleteKnownDurableAckBodyCoverage?1:0);w.Number(s.CompleteDeclaredIntentRecordBodyCoverage?1:0);
    }
    public static ProfileTransferMailOutcomeBodyCoverageData DecodeCoverage(byte[] bytes,ProfileTransferMailOutcomeHistoryBudget policy)
    {
        ArgumentNullException.ThrowIfNull(bytes);var credits=policy.RequireFiniteCredits().BodyCoverage??throw Invalid();
        Need(bytes.Length>=264&&bytes.Length<=credits.CoverageUpper);var body=policy.BodyCoverage??throw Invalid();
        var r=new Reader(bytes);r.CoverageMagic();var item=r.FixedHex();var ns=r.FixedHex();var n=r.Count(policy.MaximumAttempts);
        Need(checked(304L*n+104)<=r.Remaining);var attempts=new ProfileTransferMailOutcomeCoverageAttempt[n];var remaining=body.MaximumExpectedRecords;
        for(var a=0;a<n;a++)
        {
            var target=ReadCoverageTarget(r,true);var count=r.Count(Math.Min(policy.MaximumRecords,remaining));Need(count>=1&&checked(16L*count)<=r.Remaining);remaining-=count;
            var links=new ProfileTransferMailOutcomeBodyLink[count];for(var i=0;i<count;i++)
            {Need(r.Nonnegative()==i);ProfileTransferCapturePackTarget? actual=null;var format=0;var authenticated=0;
             if(r.Present()){actual=ReadCoverageTarget(r,false);format=r.Int();authenticated=r.Int();Need(format==2&&authenticated==1);}links[i]=new(i,actual,format,authenticated);}
            attempts[a]=new(target,Array.AsReadOnly(links));
        }
        var summary=new ProfileTransferMailOutcomeCoverageSummary(r.Nonnegative(),r.Nonnegative(),r.Nonnegative(),r.Nonnegative(),r.Nonnegative(),
            r.Nonnegative(),r.Nonnegative(),r.Present(),r.Present(),r.Present(),r.Present(),r.Present(),r.Present());r.End();Need(summary.ExactEncodedLength==bytes.Length);
        var value=new ProfileTransferMailOutcomeBodyCoverageData(item,ns,Array.AsReadOnly(attempts),summary);ValidateCoverage(value,policy);Need(MeasureCoverage(value,policy)==bytes.Length);return value;
    }
    private static ProfileTransferCapturePackTarget ReadCoverageTarget(Reader r,bool history)
    {
        var ordinal=r.Nonnegative();var group=r.UInt();Need(group>0);var item=r.FixedHex();var ns=r.FixedHex();var root=r.Int();var record=r.Nonnegative();
        var type=r.Int();var schema=r.Int();var length=r.Nonnegative();Need(length<=ProfileTransferEnvelopeLimits.MaximumPayloadBytes);var sha=r.FixedHex();var disposition=r.Int();
        Need(history?root==6&&type==64&&schema==1&&disposition==2:root==1&&type is (1 or 2)&&schema==1&&disposition is >=1 and <=4);
        return new(ordinal,group,item,ns,(ProfileTransferAssetRootKind)root,record,(ProfileTransferAssetType)type,schema,length,sha,(ProfileTransferAssetReferenceDisposition)disposition);
    }
    private sealed class Writer(byte[]? output,int capacity)
    {
        internal int Offset {get;private set;}
        private int Take(int count){Need(count>=0&&count<=capacity-Offset);var at=Offset;Offset=checked(Offset+count);return at;}
        internal void Magic(SupportedRestoreMailAssetNativeObservationKind kind,int sourceCatalog,int manifestItems)
        {
            var version=MailAssetRestoreOutcomeCodec.NativeFormatVersion(kind,sourceCatalog,manifestItems);var at=Take(8);
            if(output is not null)(version==9?"TPMH0009"u8:version==8?"TPMH0008"u8:version==7?"TPMH0007"u8:version==6?"TPMH0006"u8:version==5?"TPMH0005"u8:version==4?"TPMH0004"u8:version==3?"TPMH0003"u8:version==2?"TPMH0002"u8:"TPMH0001"u8).CopyTo(output.AsSpan(at,8));
        }
        internal void CoverageMagic(){var at=Take(8);if(output is not null)"TPMC0001"u8.CopyTo(output.AsSpan(at,8));}
        internal void Number(long value){var at=Take(8);if(output is not null)BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(at,8),value);}
        internal void Unsigned(ulong value){var at=Take(8);if(output is not null)BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(at,8),value);}
        internal void Text(string value){ArgumentNullException.ThrowIfNull(value);var count=utf8.GetByteCount(value);Number(count);var at=Take(count);if(output is not null)Need(utf8.GetBytes(value.AsSpan(),output.AsSpan(at,count))==count);}
        internal void Optional(string? value){Number(value is null?0:1);if(value is not null)Text(value);}
    }
    private sealed class Reader(byte[] input)
    {
        private int offset;private long textRemaining=long.MaxValue;
        private ReadOnlySpan<byte> Take(int count){Need(count>=0&&count<=input.Length-offset);var at=offset;offset=checked(offset+count);return input.AsSpan(at,count);}
        internal int Magic()
        {var magic=Take(8);if(magic.SequenceEqual("TPMH0009"u8))return 9;if(magic.SequenceEqual("TPMH0008"u8))return 8;if(magic.SequenceEqual("TPMH0007"u8))return 7;if(magic.SequenceEqual("TPMH0006"u8))return 6;if(magic.SequenceEqual("TPMH0005"u8))return 5;if(magic.SequenceEqual("TPMH0004"u8))return 4;if(magic.SequenceEqual("TPMH0003"u8))return 3;if(magic.SequenceEqual("TPMH0002"u8))return 2;Need(magic.SequenceEqual("TPMH0001"u8));return 1;}
        internal void CoverageMagic()=>Need(Take(8).SequenceEqual("TPMC0001"u8));
        internal int Remaining=>input.Length-offset;
        internal long Nonnegative(){var value=Number();Need(value>=0);return value;}
        internal string FixedHex(){Need(Number()==64&&Remaining>=64);var bytes=Take(64);foreach(var b in bytes)Need(b is >=48 and <=57 or >=97 and <=102);return utf8.GetString(bytes);}
        internal long Number()=>BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal ulong Unsigned()=>BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        internal int Int(){var n=Number();Need(n>=int.MinValue&&n<=int.MaxValue);return(int)n;}
        internal uint UInt(){var n=Number();Need(n>=0&&n<=uint.MaxValue);return(uint)n;}
        internal ushort UShort(){var n=Number();Need(n>=0&&n<=ushort.MaxValue);return(ushort)n;}
        internal int Count(int maximum){var n=Number();Need(n>=0&&n<=maximum&&n<=Array.MaxLength);return(int)n;}
        internal bool Present(){var n=Number();Need(n is 0 or 1);return n==1;}
        internal string Text(int maximum)
        {var n=Number();Need(n>=0&&n<=maximum&&n<=textRemaining&&n<=input.Length-offset);if(textRemaining!=long.MaxValue)textRemaining-=n;return utf8.GetString(Take((int)n));}
        internal string? Optional(int maximum)=>Present()?Text(maximum):null;
        internal void BeginTextBudget(long maximum){Need(textRemaining==long.MaxValue);textRemaining=maximum;}
        internal void EndTextBudget()=>textRemaining=long.MaxValue;
        internal void End()=>Need(offset==input.Length);
    }
}
