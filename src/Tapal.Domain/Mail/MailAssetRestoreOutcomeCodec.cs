// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Mail;

// Four separate local grammars, with exact catalogue-bound versions. No TPCA, V7, Task or portable-kind meaning is
// added here, and successful decoding confers no original effect authority.
public static class MailAssetRestoreOutcomeCodec
{
    public const int MaximumRecords = 129;
    public const int MaximumUses = 4096;
    public const int MaximumTargetRows = 4096;
    public const int MaximumMainRows = 24576;
    public const int MaximumIntentBytes = 16 * 1024 * 1024;
    public const int MaximumMainImageBytes = 64 * 1024 * 1024;
    public const int MaximumAckBytes = 8192;
    public const int MaximumTerminalBytes = 8192;
    private static readonly UTF8Encoding utf8 = new(false, true);
    public static bool Hex(string? value, int length) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static void ValidateBinding(SupportedRestoreMailAssetOutcomeBinding b)
    {
        if (!Hex(b.InstallationId,32) || !Hex(b.ProfileId,64) || !Hex(b.CreationAttemptId,32) ||
            !Hex(b.TargetEpoch,32) || !Hex(b.MainAttemptId,32) || !Hex(b.SourceEpoch,32) ||
            b.SourceEpoch == b.TargetEpoch || !Hex(b.FenceSha256,64) || !Hex(b.ManifestSha256,64) ||
            b.NativeObservationKind is not (SupportedRestoreMailAssetNativeObservationKind.PosixStat or
                SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId) ||
            !Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(b.SourceCatalog) || b.ManifestItems is <1 or >ProfileTransferEnvelopeLimits.MaximumItems || b.ExpectedMappings <0 ||
            b.QuarantineItems is <0 or >MaximumRecords || b.Records is <1 or >MaximumRecords || b.QuarantineItems>MaximumRecords-b.Records ||
            b.MaximumIntentBytes is <4096 or >MaximumIntentBytes ||
            b.MaximumMainImageBytes is <4096 or >MaximumMainImageBytes ||
            string.IsNullOrWhiteSpace(b.KeyConfiguration) || utf8.GetByteCount(b.KeyConfiguration)>4096) throw Invalid();
    }
    public static long WorkingCharge(int records, int intentBytes, int imageBytes) => checked(
        65536L + 512L * Math.Max(intentBytes,imageBytes) + 4L * (intentBytes+imageBytes) +
        records * (4L*MaximumAckBytes+4096L) + 4L*MaximumTerminalBytes + LivePublicationWorkingCharge(records) +
        TransactionFailureWorkingCharge + TypedObservationWorkingCharge(records));
    // Additional inline kind/value fields and simultaneous local/history controls.
    // The original target, capture, restart and input admissions consume this charge.
    public static long TypedObservationWorkingCharge(int records)
    {
        if(records is <1 or >MaximumRecords)throw Invalid();
        return checked(4096L+512L*(records+3L));
    }
    // Cells, fixed native/digest buffers, immutable views and references are
    // reserved before the writer factory, independently of durable ACK controls.
    public static long LivePublicationWorkingCharge(int records) => checked(8192L + 1024L * records);
    public const int TransactionFailureCapacity = 5;
    public const long TransactionFailureWorkingCharge = 1024;
    public static void CopyNativeObservationDigest(ReadOnlySpan<byte> native, Span<byte> digest)
    {
        if(native.Length!=48 || digest.Length!=32)throw Invalid();
        System.Security.Cryptography.SHA256.HashData(native,digest);
    }
    public static int NativeFormatVersion(SupportedRestoreMailAssetNativeObservationKind kind,int sourceCatalog,int manifestItems = 0)
    {
        if(!Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(sourceCatalog))throw Invalid();
        if(sourceCatalog is Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog or
            Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog || manifestItems > 129)
            return kind switch
            {
                SupportedRestoreMailAssetNativeObservationKind.PosixStat => 8,
                SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId => 9,
                _ => throw Invalid()
            };
        return kind switch
        {
            SupportedRestoreMailAssetNativeObservationKind.PosixStat => sourceCatalog is 111 or 112 or 113 or 114 or 115 ?6:sourceCatalog==110?4:sourceCatalog==109?2:1,
            SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId => sourceCatalog is 111 or 112 or 113 or 114 or 115 ?7:sourceCatalog==110?5:3,
            _ => throw Invalid()
        };
    }
    public static SupportedRestoreMailAssetNativeObservationKind NativeKindForFormatVersion(int version)=>version switch
    {
        1 or 2 or 4 or 6 or 8 => SupportedRestoreMailAssetNativeObservationKind.PosixStat,
        3 or 5 or 7 or 9 => SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId,
        _ => throw Invalid()
    };
    public static void CopyWindowsObservation(SupportedRestoreMailAssetWindowsObservation windows,Span<byte> destination)=>
        CopyNativeObservation(SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId,0,0,0,0,0,0,windows,destination);
    public static void CopyNativeObservation(SupportedRestoreMailAssetNativeObservationKind kind,
        ulong device,ulong inode,ulong owner,ulong mode,ulong volume0,ulong volume1,
        SupportedRestoreMailAssetWindowsObservation? windows,Span<byte> destination)
    {
        if(destination.Length!=48)throw Invalid();
        if(kind==SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId)
        {
            if(device!=0||inode!=0||owner!=0||mode!=0||volume0!=0||volume1!=0||windows is not { } w)throw Invalid();
            ValidateWindowsObservation(w);
            BinaryPrimitives.WriteUInt64LittleEndian(destination,w.VolumeSerialNumber);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[8..],w.FileIdLow);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[16..],w.FileIdHigh);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[24..],checked((ulong)w.PhysicalLength));
            BinaryPrimitives.WriteUInt64LittleEndian(destination[32..],w.Attributes);
            BinaryPrimitives.WriteUInt64LittleEndian(destination[40..],w.Links);
            return;
        }
        if(kind!=SupportedRestoreMailAssetNativeObservationKind.PosixStat||windows is not null)throw Invalid();
        BinaryPrimitives.WriteUInt64LittleEndian(destination,device);BinaryPrimitives.WriteUInt64LittleEndian(destination[8..],inode);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..],owner);BinaryPrimitives.WriteUInt64LittleEndian(destination[24..],mode);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[32..],volume0);BinaryPrimitives.WriteUInt64LittleEndian(destination[40..],volume1);
    }
    public static SupportedRestoreMailAssetWindowsObservation ReadWindowsObservation(ReadOnlySpan<byte> native)
    {
        if(native.Length!=48)throw Invalid();
        var w=new SupportedRestoreMailAssetWindowsObservation(BinaryPrimitives.ReadUInt64LittleEndian(native),
            BinaryPrimitives.ReadUInt64LittleEndian(native[8..]),BinaryPrimitives.ReadUInt64LittleEndian(native[16..]),
            checked((long)BinaryPrimitives.ReadUInt64LittleEndian(native[24..])),
            checked((uint)BinaryPrimitives.ReadUInt64LittleEndian(native[32..])),checked((uint)BinaryPrimitives.ReadUInt64LittleEndian(native[40..])));
        ValidateWindowsObservation(w);
        return w;
    }
    private static void ValidateWindowsObservation(SupportedRestoreMailAssetWindowsObservation w)
    {if(w.PhysicalLength<0||w.Links!=1||(w.Attributes&(0x10u|0x400u))!=0)throw Invalid();}
    public static long StagingCharge(int records, int intentBytes, int imageBytes) => checked(
        Encrypted(intentBytes)+Encrypted(imageBytes)+records*Encrypted(MaximumAckBytes)+Encrypted(MaximumTerminalBytes));
    private static long Encrypted(long length) => checked(length+20*((length+65535)/65536)+41);
    public static byte[] Encode(SupportedRestoreMailAssetIntent v)
    {
        ValidateBinding(v.Binding);
        if (v.Records.Count!=v.Binding.Records || v.Uses.Count is <1 or >MaximumUses ||
            v.TargetRows.Count is <1 or >MaximumTargetRows) throw Invalid();
        for(var i=0;i<v.Records.Count;i++)
        {
            var record=v.Records[i];string? message=null;var used=false;
            for(var j=0;j<i;j++)if(v.Records[j].PublicationToken==record.PublicationToken ||
                v.Records[j].ItemId==record.ItemId && v.Records[j].RecordOrdinal==record.RecordOrdinal)throw Invalid();
            foreach(var use in v.Uses)if(use.RecordIndex==i)
            {if(message is not null && message!=use.TargetMessageId)throw Invalid();message=use.TargetMessageId;used=true;}
            if(!used)throw Invalid();
        }
        for(var i=0;i<v.TargetRows.Count;i++)
        {
            var row=v.TargetRows[i];
            for(var j=0;j<i;j++)if(v.TargetRows[j].Id==row.Id)throw Invalid();
            if(i!=0 && ((int)v.TargetRows[i-1].Kind>(int)row.Kind || v.TargetRows[i-1].Kind==row.Kind &&
                StringComparer.Ordinal.Compare(v.TargetRows[i-1].Id,row.Id)>=0))throw Invalid();
            if(row.Kind==SupportedRestoreMailAssetTargetKind.Account)
            {if(row.ParentId is not null || row.Parts!=0 || row.Attachments!=0)throw Invalid();}
            else
            {
                var kind=row.Kind==SupportedRestoreMailAssetTargetKind.Folder?SupportedRestoreMailAssetTargetKind.Account:SupportedRestoreMailAssetTargetKind.Folder;
                if(!v.TargetRows.Any(parent=>parent.Kind==kind && parent.Id==row.ParentId))throw Invalid();
                if(row.Kind==SupportedRestoreMailAssetTargetKind.Folder && (row.Parts!=0 || row.Attachments!=0))throw Invalid();
            }
        }
        for(var i=0;i<v.Uses.Count;i++)
        {
            var u=v.Uses[i];
            if(!v.TargetRows.Any(row=>row.Kind==SupportedRestoreMailAssetTargetKind.Message && row.Id==u.TargetMessageId && row.ParentId==u.TargetFolderId) ||
                !v.TargetRows.Any(row=>row.Kind==SupportedRestoreMailAssetTargetKind.Folder && row.Id==u.TargetFolderId && row.ParentId==u.TargetAccountId) ||
                (u.SourceAttachmentId is null)!=(u.TargetAttachmentId is null))throw Invalid();
            for(var j=0;j<i;j++)if(u.TargetAttachmentId is not null && v.Uses[j].TargetAttachmentId==u.TargetAttachmentId)throw Invalid();
        }
        return Write("TPMI1",v.Binding,v.Binding.MaximumIntentBytes,w=>
        {
            w.Number(v.Records.Count);
            for(var i=0;i<v.Records.Count;i++)
            {
                var r=v.Records[i]; if(r.Index!=i || r.ManifestOrdinal<0 || r.ManifestOrdinal>=v.Binding.ManifestItems ||
                    r.RecordOrdinal<0 || r.PlaintextLength<0 || !Hex(r.ItemId,64) || !Hex(r.PlaintextSha256,64) ||
                    !Hex(r.PublicationToken,32) || r.Schema!=1 || r.Root!=(int)ProfileTransferAssetRootKind.ManagedMailboxBlob ||
                    r.Type!=(int)ProfileTransferAssetType.Attachment && r.Type!=(int)ProfileTransferAssetType.RawMime ||
                    r.Disposition!=(int)ProfileTransferAssetReferenceDisposition.Current || !Hex(r.OperationNamespace,64) ||
                    r.StageKey!=".staging/generic-publication-"+r.PublicationToken+".capture" ||
                    r.FinalKey!=(r.Type==(int)ProfileTransferAssetType.RawMime?"raw/generic-raw-"+r.PublicationToken+".eml":
                        "attachments/generic-attachment-"+r.PublicationToken+"/content.blob")) throw Invalid();
                w.Number(r.Index);w.Number(r.ManifestOrdinal);w.Text(r.ItemId);w.Number(r.PayloadGroup);w.Text(r.OperationNamespace);
                w.Number(r.RecordOrdinal);w.Number(r.Root);w.Number(r.Type);w.Number(r.Disposition);w.Number(r.Schema);
                w.Number(r.PlaintextLength);w.Text(r.PlaintextSha256);w.Text(r.PublicationToken);w.Text(r.StageKey);w.Text(r.FinalKey);
            }
            w.Number(v.Uses.Count);
            foreach(var u in v.Uses)
            {
                if(u.RecordIndex<0 || u.RecordIndex>=v.Records.Count || u.Page<0 || u.Row<0 || u.AliasOrdinal<=0 ||
                    u.NamespaceOrdinal==0 || !Hex(u.SourceSchema,64) || !Hex(u.TargetAccountId,32) ||
                    !Hex(u.TargetFolderId,32) || !Hex(u.TargetMessageId,32) || u.TargetAttachmentId is not null && !Hex(u.TargetAttachmentId,32)) throw Invalid();
                w.Number(u.RecordIndex);w.Number(u.Source);w.Number(u.Group);w.Number(u.Table);w.Number(u.KnownTable);
                w.Number(u.Page);w.Number(u.Row);w.Number(u.SourceRowId);w.Text(u.SourceSchema);w.Number(u.Field);
                w.Number(u.NamespaceOrdinal);w.Number(u.AliasOrdinal);w.Text(u.SourceAccountId);w.Text(u.SourceFolderId);
                w.Text(u.SourceMessageId);w.Optional(u.SourceAttachmentId);w.Text(u.TargetAccountId);w.Text(u.TargetFolderId);
                w.Text(u.TargetMessageId);w.Optional(u.TargetAttachmentId);
            }
            w.Number(v.TargetRows.Count);
            foreach(var r in v.TargetRows)
            {
                if((int)r.Kind is <1 or >3 ||
                    !Hex(r.Id,32) || r.ParentId is not null && !Hex(r.ParentId,32) || r.Parts is <0 or >MaximumUses || r.Attachments is <0 or >MaximumUses ||
                    (long)r.Parts+r.Attachments>MaximumUses) throw Invalid();
                w.Number((int)r.Kind);w.Text(r.Id);w.Optional(r.ParentId);w.Number(r.Parts);w.Number(r.Attachments);
            }
        });
    }
    public static byte[] Encode(SupportedRestoreMailAssetFileAck v) => Write("TPMF1",v.Binding,MaximumAckBytes,w=>
    {
        if(v.AcknowledgementOrdinal<0 || v.AcknowledgementOrdinal>=v.Binding.Records || v.RecordIndex<0 || v.RecordIndex>=v.Binding.Records || !Hex(v.IntentSha256,64) ||
            !Hex(v.PreviousAckSha256,64) || !Hex(v.NativeObservationSha256,64)) throw Invalid();
        Span<byte> native=stackalloc byte[48];Span<byte> digest=stackalloc byte[32];
        CopyNativeObservation(v.Binding.NativeObservationKind,v.Device,v.Inode,v.Owner,v.Mode,v.Volume0,v.Volume1,v.WindowsObservation,native);
        CopyNativeObservationDigest(native,digest);
        if(Convert.ToHexStringLower(digest)!=v.NativeObservationSha256)throw Invalid();
        w.Number(v.AcknowledgementOrdinal);w.Number(v.RecordIndex);w.Text(v.IntentSha256);w.Text(v.PreviousAckSha256);
        for(var word=0;word<6;word++)w.Unsigned(BinaryPrimitives.ReadUInt64LittleEndian(native.Slice(word*8,8)));
        w.Text(v.NativeObservationSha256);
    });
    public static byte[] Encode(SupportedRestoreMailAssetMainPrecommit v) => Write("TPMP1",v.Binding,v.Binding.MaximumMainImageBytes,w=>
    {
        if(!Hex(v.IntentSha256,64) || !Hex(v.FinalAckSha256,64) || v.Rows.Count is <1 or >MaximumMainRows) throw Invalid();
        w.Text(v.IntentSha256);w.Text(v.FinalAckSha256);w.Number(v.Rows.Count);
        foreach(var row in v.Rows)
        {
            if(row.Table is <1 or >7 || row.Fields.Count is <1 or >32) throw Invalid();
            w.Number(row.Table);w.Text(row.Key);w.Number(row.Fields.Count);
            foreach(var cell in row.Fields)
            {
                if((int)cell.Kind is <0 or >2 ||
                    cell.Kind!=SupportedRestoreMailAssetCellKind.Text && cell.Text is not null ||
                    cell.Kind!=SupportedRestoreMailAssetCellKind.Integer && cell.Integer!=0) throw Invalid();
                w.Number((int)cell.Kind);
                if(cell.Kind==SupportedRestoreMailAssetCellKind.Text)w.Text(cell.Text ?? throw Invalid());
                if(cell.Kind==SupportedRestoreMailAssetCellKind.Integer)w.Number(cell.Integer);
            }
        }
    });
    public static byte[] Encode(SupportedRestoreMailAssetMainTerminal v) => Write("TPMT1",v.Binding,MaximumTerminalBytes,w=>
    {
        if(v.Fact is not (SupportedRestoreMailAssetMainFact.CommitReturned or SupportedRestoreMailAssetMainFact.RollbackReturned) ||
            !Hex(v.IntentSha256,64) || !Hex(v.FinalAckSha256,64) || v.AcknowledgedRecords<0 || v.AcknowledgedRecords>v.Binding.Records ||
            v.PrecommitSha256 is not null && !Hex(v.PrecommitSha256,64) ||
            v.Fact==SupportedRestoreMailAssetMainFact.CommitReturned && (v.AcknowledgedRecords!=v.Binding.Records || v.PrecommitSha256 is null)) throw Invalid();
        w.Number((int)v.Fact);w.Text(v.IntentSha256);w.Number(v.AcknowledgedRecords);w.Text(v.FinalAckSha256);w.Optional(v.PrecommitSha256);
    });
    public static SupportedRestoreMailAssetIntent DecodeIntent(byte[] bytes,int maximumIntentBytes=MaximumIntentBytes,int maximumImageBytes=MaximumMainImageBytes) =>
        DecodeIntentCore(bytes,maximumIntentBytes,maximumImageBytes,MaximumRecords,MaximumUses,MaximumTargetRows);
    // Count ceilings are finite caller admission data. Authentication/source
    // ownership remains the actual retained reader's work before this decoder.
    public static SupportedRestoreMailAssetIntent DecodeIntentBounded(byte[] bytes,int maximumIntentBytes,int maximumImageBytes,
        int maximumRecords,int maximumUses,int maximumTargetRows)
    {
        if(maximumRecords is <1 or >MaximumRecords || maximumUses is <1 or >MaximumUses ||
            maximumTargetRows is <1 or >MaximumTargetRows)throw Invalid();
        return DecodeIntentCore(bytes,maximumIntentBytes,maximumImageBytes,maximumRecords,maximumUses,maximumTargetRows);
    }
    private static SupportedRestoreMailAssetIntent DecodeIntentCore(byte[] bytes,int maximumIntentBytes,int maximumImageBytes,
        int maximumRecords,int maximumUses,int maximumTargetRows)
    {
        var r=new Reader(bytes,"TPMI1",maximumIntentBytes);var b=r.Binding();
        if(b.MaximumIntentBytes>maximumIntentBytes || b.MaximumMainImageBytes>maximumImageBytes || b.Records>maximumRecords)throw Invalid();
        var records=new SupportedRestoreMailAssetRecord[r.Count(maximumRecords)];
        for(var i=0;i<records.Length;i++)records[i]=new(r.Int(),r.Int(),r.Text(),r.UInt(),r.Text(),r.Number(),r.Int(),r.Int(),r.Int(),r.Int(),r.Number(),r.Text(),r.Text(),r.Text(),r.Text());
        var uses=new SupportedRestoreMailAssetUse[r.Count(maximumUses)];
        for(var i=0;i<uses.Length;i++)uses[i]=new(r.Int(),r.UShort(),r.UInt(),r.UShort(),r.UShort(),r.Number(),r.Number(),r.Number(),r.Text(),r.Int(),r.UShort(),r.Number(),r.Text(),r.Text(),r.Text(),r.Optional(),r.Text(),r.Text(),r.Text(),r.Optional());
        var rows=new SupportedRestoreMailAssetTargetRow[r.Count(maximumTargetRows)];
        for(var i=0;i<rows.Length;i++)rows[i]=new((SupportedRestoreMailAssetTargetKind)r.Int(),r.Text(),r.Optional(),r.Int(),r.Int());
        r.End();var result=new SupportedRestoreMailAssetIntent(b,Array.AsReadOnly(records),Array.AsReadOnly(uses),Array.AsReadOnly(rows));Canonical(bytes,Encode(result));return result;
    }
    public static SupportedRestoreMailAssetFileAck DecodeFileAck(byte[] bytes)
    {
        var r=new Reader(bytes,"TPMF1",MaximumAckBytes);var b=r.Binding();
        var ordinal=r.Int();var record=r.Int();var intent=r.Text();var previous=r.Text();
        SupportedRestoreMailAssetFileAck v;
        if(b.NativeObservationKind==SupportedRestoreMailAssetNativeObservationKind.WindowsNtfsFileId)
        {
            var windows=new SupportedRestoreMailAssetWindowsObservation(r.Unsigned(),r.Unsigned(),r.Unsigned(),
                checked((long)r.Unsigned()),checked((uint)r.Unsigned()),checked((uint)r.Unsigned()));
            v=new(b,ordinal,record,intent,previous,0,0,0,0,0,0,r.Text()){WindowsObservation=windows};
        }
        else v=new(b,ordinal,record,intent,previous,r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Unsigned(),r.Text());
        r.End();Canonical(bytes,Encode(v));return v;
    }
    public static SupportedRestoreMailAssetMainPrecommit DecodePrecommit(byte[] bytes,int maximumImageBytes=MaximumMainImageBytes) =>
        DecodePrecommitCore(bytes,maximumImageBytes,MaximumRecords,MaximumMainRows);
    public static SupportedRestoreMailAssetMainPrecommit DecodePrecommitBounded(byte[] bytes,int maximumImageBytes,
        int maximumRecords,int maximumMainRows)
    {
        if(maximumRecords is <1 or >MaximumRecords || maximumMainRows is <1 or >MaximumMainRows)throw Invalid();
        return DecodePrecommitCore(bytes,maximumImageBytes,maximumRecords,maximumMainRows);
    }
    private static SupportedRestoreMailAssetMainPrecommit DecodePrecommitCore(byte[] bytes,int maximumImageBytes,
        int maximumRecords,int maximumMainRows)
    {
        var r=new Reader(bytes,"TPMP1",maximumImageBytes);var b=r.Binding();
        if(b.MaximumMainImageBytes>maximumImageBytes || b.Records>maximumRecords)throw Invalid();var intent=r.Text();var ack=r.Text();
        var rows=new SupportedRestoreMailAssetMainRow[r.Count(maximumMainRows)];
        for(var i=0;i<rows.Length;i++)
        {
            var table=r.Int();var key=r.Text();var cells=new SupportedRestoreMailAssetCell[r.Count(32)];
            for(var j=0;j<cells.Length;j++){var kind=(SupportedRestoreMailAssetCellKind)r.Int();cells[j]=new(kind,kind==SupportedRestoreMailAssetCellKind.Text?r.Text():null,kind==SupportedRestoreMailAssetCellKind.Integer?r.Number():0);}
            rows[i]=new(table,key,Array.AsReadOnly(cells));
        }
        r.End();var v=new SupportedRestoreMailAssetMainPrecommit(b,intent,ack,Array.AsReadOnly(rows));Canonical(bytes,Encode(v));return v;
    }
    public static SupportedRestoreMailAssetMainTerminal DecodeTerminal(byte[] bytes)
    {
        var r=new Reader(bytes,"TPMT1",MaximumTerminalBytes);var v=new SupportedRestoreMailAssetMainTerminal(r.Binding(),(SupportedRestoreMailAssetMainFact)r.Int(),r.Text(),r.Int(),r.Text(),r.Optional());r.End();Canonical(bytes,Encode(v));return v;
    }
    private static void Canonical(byte[] source,byte[] encoded)
    {try{if(!source.AsSpan().SequenceEqual(encoded))throw Invalid();}finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(encoded);}}
    private static ReadOnlySpan<byte> Tag(string tag,int version) => (tag,version) switch
    {
        ("TPMI1",1) => "TPMI1"u8,("TPMI1",2) => "TPMI2"u8,("TPMI1",3) => "TPMI3"u8,("TPMI1",4) => "TPMI4"u8,("TPMI1",5) => "TPMI5"u8,("TPMI1",6) => "TPMI6"u8,("TPMI1",7) => "TPMI7"u8,("TPMI1",8) => "TPMI8"u8,("TPMI1",9) => "TPMI9"u8,
        ("TPMF1",1) => "TPMF1"u8,("TPMF1",2) => "TPMF2"u8,("TPMF1",3) => "TPMF3"u8,("TPMF1",4) => "TPMF4"u8,("TPMF1",5) => "TPMF5"u8,("TPMF1",6) => "TPMF6"u8,("TPMF1",7) => "TPMF7"u8,("TPMF1",8) => "TPMF8"u8,("TPMF1",9) => "TPMF9"u8,
        ("TPMP1",1) => "TPMP1"u8,("TPMP1",2) => "TPMP2"u8,("TPMP1",3) => "TPMP3"u8,("TPMP1",4) => "TPMP4"u8,("TPMP1",5) => "TPMP5"u8,("TPMP1",6) => "TPMP6"u8,("TPMP1",7) => "TPMP7"u8,("TPMP1",8) => "TPMP8"u8,("TPMP1",9) => "TPMP9"u8,
        ("TPMT1",1) => "TPMT1"u8,("TPMT1",2) => "TPMT2"u8,("TPMT1",3) => "TPMT3"u8,("TPMT1",4) => "TPMT4"u8,("TPMT1",5) => "TPMT5"u8,("TPMT1",6) => "TPMT6"u8,("TPMT1",7) => "TPMT7"u8,("TPMT1",8) => "TPMT8"u8,("TPMT1",9) => "TPMT9"u8,
        _ => throw Invalid()
    };
    private static byte[] Write(string tag,SupportedRestoreMailAssetOutcomeBinding b,int capacity,Action<Writer> body)
    {
        ValidateBinding(b);var w=new Writer(capacity);
        try{w.Raw(Tag(tag,NativeFormatVersion(b.NativeObservationKind,b.SourceCatalog,b.ManifestItems)));w.Binding(b);body(w);return w.Finish();}finally{w.Clear();}
    }
    private sealed class Writer(int capacity)
    {
        private readonly byte[] bytes=new byte[capacity];private int position;
        internal void Raw(ReadOnlySpan<byte> value){if(value.Length>bytes.Length-position)throw Invalid();value.CopyTo(bytes.AsSpan(position));position+=value.Length;}
        internal void Number(long n){Span<byte> v=stackalloc byte[8];BinaryPrimitives.WriteInt64LittleEndian(v,n);Raw(v);}
        internal void Unsigned(ulong n){Span<byte> v=stackalloc byte[8];BinaryPrimitives.WriteUInt64LittleEndian(v,n);Raw(v);}
        internal void Text(string text){var count=utf8.GetByteCount(text);Number(count);if(count>bytes.Length-position)throw Invalid();position+=utf8.GetBytes(text,bytes.AsSpan(position,count));}
        internal void Optional(string? value){Number(value is null?0:1);if(value is not null)Text(value);}
        internal void Binding(SupportedRestoreMailAssetOutcomeBinding b){Text(b.InstallationId);Text(b.ProfileId);Text(b.CreationAttemptId);Text(b.TargetEpoch);Text(b.MainAttemptId);Text(b.FenceSha256);Text(b.SourceEpoch);Text(b.ManifestSha256);Number(b.SourceCatalog);Number(b.ManifestItems);Number(b.ExpectedMappings);Number(b.QuarantineItems);Number(b.Records);Text(b.KeyConfiguration);Number(b.MaximumIntentBytes);Number(b.MaximumMainImageBytes);}
        internal byte[] Finish()=>bytes.AsSpan(0,position).ToArray();
        internal void Clear()=>System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
    }
    private sealed class Reader
    {
        private readonly byte[] bytes;private readonly int version;private int position;
        internal Reader(byte[] bytes,string tag,int maximum)
        {
            this.bytes=bytes;if(bytes.Length<5 || bytes.Length>maximum)throw Invalid();
            version=bytes.AsSpan(0,5).SequenceEqual(Tag(tag,9))?9:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,8))?8:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,7))?7:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,6))?6:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,5))?5:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,4))?4:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,3))?3:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,2))?2:
                bytes.AsSpan(0,5).SequenceEqual(Tag(tag,1))?1:throw Invalid();
            position=5;
        }
        private ReadOnlySpan<byte> Take(int count){if(count<0 || count>bytes.Length-position)throw Invalid();var v=bytes.AsSpan(position,count);position+=count;return v;}
        internal long Number()=>BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal ulong Unsigned()=>BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        internal int Int()=>checked((int)Number());internal uint UInt()=>checked((uint)Number());internal ushort UShort()=>checked((ushort)Number());
        internal int Count(int maximum){var count=Int();if(count<0 || count>maximum || count>bytes.Length-position)throw Invalid();return count;}
        internal string Text(){var count=Int();return utf8.GetString(Take(count));}
        internal string? Optional()=>Number() switch{0=>null,1=>Text(),_=>throw Invalid()};
        internal SupportedRestoreMailAssetOutcomeBinding Binding(){var b=new SupportedRestoreMailAssetOutcomeBinding(Text(),Text(),Text(),Text(),Text(),Text(),Text(),Text(),Int(),Int(),Number(),Int(),Int(),Text(),Int(),Int()){NativeObservationKind=NativeKindForFormatVersion(version)};ValidateBinding(b);if(NativeFormatVersion(b.NativeObservationKind,b.SourceCatalog,b.ManifestItems)!=version)throw Invalid();return b;}
        internal void End(){if(position!=bytes.Length)throw Invalid();}
    }
    private static InvalidDataException Invalid()=>new("The bounded local Mail outcome is invalid.");
}
