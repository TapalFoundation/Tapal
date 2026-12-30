using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public static partial class RuleOriginalUndoCodec
{
    public static RuleOriginalEncodedReceipt EncodeReceipt(RuleOriginalEncodedUndo originalUndo,
        IReadOnlyList<RuleOriginalUndoMoveReceipt> moves)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return EncodeReceiptWithPhysicalOwnership(ownership , originalUndo, moves);
        }

        ArgumentNullException.ThrowIfNull(originalUndo); ArgumentNullException.ThrowIfNull(moves);
        if (moves.Count != originalUndo.Request.Moves.Count) throw Invalid();
        using var stream=new MemoryStream(); using(var writer=new BinaryWriter(stream,Utf8,leaveOpen:true))
        {
            writer.Write("Tapal.RuleOriginalUndoReceipt.v3"); writer.Write(originalUndo.Request.UndoId);writer.Write(originalUndo.Sha256);writer.Write(moves.Count);
            for(var i=0;i<moves.Count;i++)
            {
                var actual=moves[i]??throw Invalid();var expected=originalUndo.Request.Moves[i];
                var queued=expected.CreationIdentity is not null;
                if(actual.OriginalGroupOrdinal!=expected.OriginalGroupOrdinal || actual.AccountId!=expected.AccountId || actual.MessageId!=expected.MessageId ||
                    actual.MessageLocalIncarnationToken!=expected.MessageLocalIncarnationToken || actual.AccountIncarnationId!=originalUndo.Request.SourceRosterIdentity.AccountIncarnationId ||
                    actual.PreviousFolderId!=expected.CurrentFolder.Id || actual.RestoredFolderId!=expected.RestoreFolder.Id ||
                    actual.PreviousPlacementGeneration!=expected.ExpectedCommittedPlacementGeneration || !Hex(actual.RestoredPlacementGeneration,32) ||
                    actual.RestoredPlacementGeneration==actual.PreviousPlacementGeneration ||
                    (queued ? actual.RestoreOperationKind!=MessageOperationKind.Restore || actual.RestoreOperationId!=RestoreQueueId(originalUndo.Request.UndoId,expected.OriginalGroupOrdinal)
                        : actual.RestoreOperationId is not null || actual.RestoreOperationKind is not null)) throw Invalid();
                writer.Write(actual.OriginalGroupOrdinal);writer.Write(actual.AccountId);writer.Write(actual.MessageId);writer.Write(actual.MessageLocalIncarnationToken);
                writer.Write(actual.AccountIncarnationId);writer.Write(actual.PreviousFolderId);writer.Write(actual.RestoredFolderId);
                writer.Write(actual.PreviousPlacementGeneration);writer.Write(actual.RestoredPlacementGeneration);
                WriteOptional(writer,actual.RestoreOperationId);writer.Write(actual.RestoreOperationKind.HasValue);if(actual.RestoreOperationKind is { } kind)writer.Write((int)kind);
            }
        }
        if(stream.Length is <1 or >MaximumBytes)throw Invalid();return new(stream.ToArray());
    }

    public static bool TryDecodeReceipt(RuleOriginalEncodedUndo undo,IReadOnlyList<byte> input,string expectedHash,
        out IReadOnlyList<RuleOriginalUndoMoveReceipt>? moves)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return TryDecodeReceiptWithPhysicalOwnership(ownership , undo, input, expectedHash, out moves);
        }

        moves=null;
        try
        {
            if(input is null || input.Count is <1 or >MaximumBytes || !Hex(expectedHash,64))return false;
            var bytes=input.ToArray();if(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=expectedHash)return false;
            using var stream=new MemoryStream(bytes,false);using var reader=new BinaryReader(stream,Utf8,leaveOpen:true);
            if(ReadText(reader)!="Tapal.RuleOriginalUndoReceipt.v3" || ReadText(reader)!=undo.Request.UndoId || ReadText(reader)!=undo.Sha256)return false;
            var count=reader.ReadInt32();if(count!=undo.Request.Moves.Count || count is <1 or >256)return false;
            var values=new RuleOriginalUndoMoveReceipt[count];
            for(var i=0;i<count;i++)values[i]=new(reader.ReadInt32(),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),
                ReadText(reader),ReadText(reader),ReadOptional(reader),ReadBoolean(reader)?(MessageOperationKind)reader.ReadInt32():null);
            if(stream.Position!=stream.Length)return false;
            var canonical=EncodeReceipt(undo,values);if(!bytes.AsSpan().SequenceEqual(canonical.CopyBytes()))return false;
            moves=Array.AsReadOnly(values);return true;
        }
        catch(Exception error) when(error is IOException or ArgumentException or OverflowException){return false;}
    }
    private static RuleOriginalEncodedReceipt EncodeReceiptWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, RuleOriginalEncodedUndo originalUndo,
        IReadOnlyList<RuleOriginalUndoMoveReceipt> moves)
    {
        ArgumentNullException.ThrowIfNull(originalUndo); ArgumentNullException.ThrowIfNull(moves);
        if (moves.Count != originalUndo.Request.Moves.Count) throw Invalid();
        using var streamOwner=ownership.CreateStream(MaximumBytes); var stream=streamOwner.Value;
            try
            {
 using(var writerOwner=ownership.Acquire(() => new RuleOriginalSourceSqlCodecOwnership.OwnedBinaryWriter(stream,Utf8,ownership), value => value.Dispose()))
        {
            var writer=writerOwner.Value;
            try
            {

            writer.Write("Tapal.RuleOriginalUndoReceipt.v3"); writer.Write(originalUndo.Request.UndoId);writer.Write(originalUndo.Sha256);writer.Write(moves.Count);
            for(var i=0;i<moves.Count;i++)
            {
                var actual=moves[i]??throw Invalid();var expected=originalUndo.Request.Moves[i];
                var queued=expected.CreationIdentity is not null;
                if(actual.OriginalGroupOrdinal!=expected.OriginalGroupOrdinal || actual.AccountId!=expected.AccountId || actual.MessageId!=expected.MessageId ||
                    actual.MessageLocalIncarnationToken!=expected.MessageLocalIncarnationToken || actual.AccountIncarnationId!=originalUndo.Request.SourceRosterIdentity.AccountIncarnationId ||
                    actual.PreviousFolderId!=expected.CurrentFolder.Id || actual.RestoredFolderId!=expected.RestoreFolder.Id ||
                    actual.PreviousPlacementGeneration!=expected.ExpectedCommittedPlacementGeneration || !Hex(actual.RestoredPlacementGeneration,32) ||
                    actual.RestoredPlacementGeneration==actual.PreviousPlacementGeneration ||
                    (queued ? actual.RestoreOperationKind!=MessageOperationKind.Restore || actual.RestoreOperationId!=RestoreQueueId(originalUndo.Request.UndoId,expected.OriginalGroupOrdinal)
                        : actual.RestoreOperationId is not null || actual.RestoreOperationKind is not null)) throw Invalid();
                writer.Write(actual.OriginalGroupOrdinal);writer.Write(actual.AccountId);writer.Write(actual.MessageId);writer.Write(actual.MessageLocalIncarnationToken);
                writer.Write(actual.AccountIncarnationId);writer.Write(actual.PreviousFolderId);writer.Write(actual.RestoredFolderId);
                writer.Write(actual.PreviousPlacementGeneration);writer.Write(actual.RestoredPlacementGeneration);
                WriteOptional(writer,actual.RestoreOperationId);writer.Write(actual.RestoreOperationKind.HasValue);if(actual.RestoreOperationKind is { } kind)writer.Write((int)kind);
            }

            }
            catch (Exception body)
            {
                writerOwner.RecordBodyFailure(body);
                streamOwner.RecordBodyFailure(body);
                throw;
            }
}
        if(stream.Length is <1 or >MaximumBytes)throw Invalid();return new(ownership.Produce(() => stream.ToArray(), output: true).Value);

            }
            catch (Exception body)
            {
                streamOwner.RecordBodyFailure(body);
                throw;
            }}

    private static bool TryDecodeReceiptWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, RuleOriginalEncodedUndo undo,IReadOnlyList<byte> input,string expectedHash,
        out IReadOnlyList<RuleOriginalUndoMoveReceipt>? moves)
    {
        moves=null;
        try
        {
            if(input is null || input.Count is <1 or >MaximumBytes || !Hex(expectedHash,64))return false;
            var bytes=ownership.Produce(() => input.ToArray()).Value;if(RuleOriginalExecutionCodec.Hash(bytes)!=expectedHash)return false;
            using var streamOwner=ownership.Acquire(() => new MemoryStream(bytes,false), value => value.Dispose()); var stream=streamOwner.Value;using var readerOwner=ownership.Acquire(() => new BinaryReader(stream,Utf8,leaveOpen:true), value => value.Dispose()); var reader=readerOwner.Value;
            try
            {
            if(ReadText(reader)!="Tapal.RuleOriginalUndoReceipt.v3" || ReadText(reader)!=undo.Request.UndoId || ReadText(reader)!=undo.Sha256)return false;
            var count=reader.ReadInt32();if(count!=undo.Request.Moves.Count || count is <1 or >256)return false;
            var values=new RuleOriginalUndoMoveReceipt[count];
            for(var i=0;i<count;i++)values[i]=new(reader.ReadInt32(),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),ReadText(reader),
                ReadText(reader),ReadText(reader),ReadOptional(reader),ReadBoolean(reader)?(MessageOperationKind)reader.ReadInt32():null);
            if(stream.Position!=stream.Length)return false;
            RuleOriginalEncodedReceipt canonical; using (ownership.TemporaryOutputs()) canonical=EncodeReceipt(undo,values);if(!bytes.AsSpan().SequenceEqual(ownership.Produce(() => canonical.CopyBytes()).Value))return false;
            moves=Array.AsReadOnly(values);return true;

            }
            catch (Exception body)
            {
                readerOwner.RecordBodyFailure(body);
                streamOwner.RecordBodyFailure(body);
                throw;
            }
        }
        catch(Exception error) when(error is IOException or ArgumentException or OverflowException){return false;}
    }

}
