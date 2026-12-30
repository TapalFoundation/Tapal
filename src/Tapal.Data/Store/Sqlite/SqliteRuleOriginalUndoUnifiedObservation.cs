using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task<RuleOriginalExecutionObservation> ReadExactOriginalUndoUnifiedAsync(SqliteConnection connection,
        SqliteTransaction transaction,RuleOriginalExecutionObservationRequest request,string epoch,long head,CancellationToken cancellationToken)
    {
        SqliteCommand? sourceQuery=null;SqliteDataReader? sourceReader=null;string? sourceId=null;Exception? first=null;bool corrupt=false;
        try
        {
            sourceQuery=CreateCommand(connection,"""
                SELECT CASE WHEN typeof(source_execution_id)='text' AND length(CAST(source_execution_id AS BLOB))=32
                    AND instr(source_execution_id,char(0))=0 THEN source_execution_id ELSE NULL END
                FROM rule_original_undos WHERE undo_id=$id COLLATE BINARY LIMIT 2;
                """,transaction);AddParameter(sourceQuery,"$id",request.ExecutionId);
            sourceReader=await AcquireProfileSqlPhysicalResourceAsync(async () => await sourceQuery.ExecuteReaderAsync(cancellationToken));
            if(await sourceReader.ReadAsync(cancellationToken))
            {
                if(sourceReader.IsDBNull(0))corrupt=true;
                else {sourceId=sourceReader.GetString(0);corrupt=!IsLowerHex(sourceId,32);}
                if(await sourceReader.ReadAsync(cancellationToken))corrupt=true;
            }
        }
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally
        {if(sourceReader is not null)try{await RetireProfileSqlResourceAsync(sourceReader);}catch(Exception error){first??=error;}
            if(sourceQuery is not null)try{await RetireProfileSqlResourceAsync(sourceQuery);}catch(Exception error){first??=error;}}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
        if(corrupt)return Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal,epoch,head);
        if(sourceId is null)return Held(RuleOriginalExecutionObservationDisposition.OriginalMissingHeld,epoch,head);
        if(request.RequestFingerprint!=request.ExpectedRosterSha256)return Held(RuleOriginalExecutionObservationDisposition.ForeignOriginal,epoch,head);
        var actual=await ReadExactOriginalUndoObservationAsync(connection,transaction,new(request.ExecutionId,request.ProfileFingerprint,
            epoch,request.ExpectedRosterSha256,sourceId,request.MinimumJournalHeadRevision),epoch,head,null,cancellationToken);
        if(actual.OriginalUndo is not { } undo)return Held(RuleOriginalExecutionObservationDisposition.CorruptOriginal,epoch,head);
        var disposition=actual.Disposition switch
        {
            RuleOriginalUndoObservationDisposition.Pending=>RuleOriginalExecutionObservationDisposition.OriginalPending,
            RuleOriginalUndoObservationDisposition.Held=>RuleOriginalExecutionObservationDisposition.OriginalMovesUndoHeld,
            RuleOriginalUndoObservationDisposition.AcknowledgedLocal=>RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal,
            _=>RuleOriginalExecutionObservationDisposition.CorruptOriginal
        };
        var receipt=disposition==RuleOriginalExecutionObservationDisposition.OriginalMovesUndoAcknowledgedLocal?
            RuleOriginalUndoCodec.EncodeReceipt(undo,actual.Moves!).Bytes:null;
        return new(disposition,epoch,head,undo.Sha256,actual.ReceiptSha256,undo.MoveGroupCount,undo.MoveGroupCount,undo.Bytes,receipt)
        {RosterFormatVersion=3,OriginalUndo=undo,OriginalUndoMoves=actual.Moves,OriginalUndoHeldReason=actual.HeldReason};
    }
}
