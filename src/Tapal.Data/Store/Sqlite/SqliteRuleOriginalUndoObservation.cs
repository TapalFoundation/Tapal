using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task<bool> HasOriginalUndoTableAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken cancellationToken) => await ScalarAsync<long>(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'rule_original_undos' COLLATE BINARY;",
            cancellationToken,transaction)==1;

    private static async Task<RuleOriginalUndoObservation> ReadExactOriginalUndoObservationAsync(SqliteConnection connection,
        SqliteTransaction transaction,RuleOriginalUndoObservationRequest request,string epoch,long head,int? count,CancellationToken cancellationToken)
    {
        SqliteCommand? command=null;SqliteDataReader? reader=null;RuleOriginalUndoObservation? result=null;Exception? first=null;
        try
        {
            command=CreateCommand(connection,"""
                SELECT CASE WHEN typeof(database_epoch)='text' AND length(CAST(database_epoch AS BLOB))=32 AND instr(database_epoch,char(0))=0 THEN database_epoch ELSE NULL END,
                    CASE WHEN typeof(profile_fingerprint)='text' AND length(CAST(profile_fingerprint AS BLOB))=64 AND instr(profile_fingerprint,char(0))=0 THEN profile_fingerprint ELSE NULL END,
                    CASE WHEN typeof(source_execution_id)='text' AND length(CAST(source_execution_id AS BLOB))=32 AND instr(source_execution_id,char(0))=0 THEN source_execution_id ELSE NULL END,
                    CASE WHEN typeof(undo_sha256)='text' AND length(CAST(undo_sha256 AS BLOB))=64 AND instr(undo_sha256,char(0))=0 THEN undo_sha256 ELSE NULL END,
                    CASE WHEN typeof(undo_bytes)='blob' AND length(undo_bytes) BETWEEN 1 AND 1048576 THEN undo_bytes ELSE NULL END,
                    CASE WHEN typeof(move_group_count)='integer' AND move_group_count BETWEEN 1 AND 256 THEN move_group_count ELSE NULL END,
                    CASE WHEN typeof(state)='text' AND state IN ('pending','held','acknowledged') THEN state ELSE NULL END,
                    CASE WHEN typeof(receipt_sha256)='text' AND length(CAST(receipt_sha256 AS BLOB))=64 AND instr(receipt_sha256,char(0))=0 THEN receipt_sha256 ELSE NULL END,
                    CASE WHEN typeof(receipt_bytes)='blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576 THEN receipt_bytes ELSE NULL END,
                    CASE WHEN typeof(held_reason)='text' AND length(CAST(held_reason AS BLOB)) BETWEEN 1 AND 8192 AND instr(held_reason,char(0))=0 THEN held_reason ELSE NULL END,
                    CASE WHEN typeof(reservation_revision)='integer' AND reservation_revision>0 THEN reservation_revision ELSE NULL END,
                    CASE WHEN typeof(terminal_revision)='integer' AND terminal_revision>reservation_revision THEN terminal_revision ELSE NULL END,
                    CASE WHEN typeof(prior_held_undo_id)='text' AND length(CAST(prior_held_undo_id AS BLOB))=32 AND instr(prior_held_undo_id,char(0))=0 THEN prior_held_undo_id ELSE NULL END,
                    CASE WHEN receipt_sha256 IS NULL OR (typeof(receipt_sha256)='text' AND length(CAST(receipt_sha256 AS BLOB))=64 AND instr(receipt_sha256,char(0))=0) THEN 1 ELSE 0 END,
                    CASE WHEN receipt_bytes IS NULL OR (typeof(receipt_bytes)='blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576) THEN 1 ELSE 0 END,
                    CASE WHEN held_reason IS NULL OR (typeof(held_reason)='text' AND length(CAST(held_reason AS BLOB)) BETWEEN 1 AND 8192 AND instr(held_reason,char(0))=0) THEN 1 ELSE 0 END,
                    CASE WHEN terminal_revision IS NULL OR (typeof(terminal_revision)='integer' AND terminal_revision>reservation_revision) THEN 1 ELSE 0 END,
                    CASE WHEN prior_held_undo_id IS NULL OR (typeof(prior_held_undo_id)='text' AND length(CAST(prior_held_undo_id AS BLOB))=32 AND instr(prior_held_undo_id,char(0))=0) THEN 1 ELSE 0 END
                FROM rule_original_undos WHERE undo_id=$id COLLATE BINARY LIMIT 2;
                """,transaction);
            AddParameter(command,"$id",request.UndoId);reader=await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            RuleOriginalUndoObservation Bad()=>new(RuleOriginalUndoObservationDisposition.CorruptOrForeign,epoch,head,count,null,null,null,null);
            if(!await reader.ReadAsync(cancellationToken))result=new(RuleOriginalUndoObservationDisposition.MissingHeld,epoch,head,count,null,null,null,null);
            else if(reader.IsDBNull(0)||reader.IsDBNull(1)||reader.IsDBNull(2)||reader.IsDBNull(3)||reader.IsDBNull(4)||reader.IsDBNull(5)||reader.IsDBNull(6)||reader.IsDBNull(10) ||
                reader.GetInt64(13)!=1 || reader.GetInt64(14)!=1 || reader.GetInt64(15)!=1 || reader.GetInt64(16)!=1 || reader.GetInt64(17)!=1 ||
                reader.GetString(0)!=epoch || reader.GetString(1)!=request.ProfileFingerprint || reader.GetString(2)!=request.SourceExecutionId ||
                reader.GetString(3)!=request.ExpectedUndoSha256 || reader.GetInt64(10)<=0 || reader.GetInt64(10)>head ||
                !RuleOriginalUndoCodec.TryDecode(Array.AsReadOnly(reader.GetFieldValue<byte[]>(4)),request.ExpectedUndoSha256,out var decoded))result=Bad();
            else
            {
                var undo=decoded!;var value=undo.Request;
                if(value.UndoId!=request.UndoId || value.SourceOriginal.ExecutionId!=request.SourceExecutionId || value.SourceOriginal.ExpectedDatabaseEpoch!=epoch ||
                    value.SourceOriginal.ProfileFingerprint!=request.ProfileFingerprint || value.SourceOriginal.MinimumJournalHeadRevision>head ||
                    reader.GetInt64(5)!=undo.MoveGroupCount || (reader.IsDBNull(12)?null:reader.GetString(12))!=value.ReviewedPreviousHeldUndoId)result=Bad();
                else
                {
                    var state=reader.GetString(6);var terminal=reader.IsDBNull(11)?(long?)null:reader.GetInt64(11);
                    if(state=="pending" && terminal is null && reader.IsDBNull(7)&&reader.IsDBNull(8)&&reader.IsDBNull(9))
                        result=new(RuleOriginalUndoObservationDisposition.Pending,epoch,head,count,undo,[],null,null);
                    else if(terminal is null || terminal<=reader.GetInt64(10) || terminal>head)result=Bad();
                    else if(state=="held" && reader.IsDBNull(7)&&reader.IsDBNull(8)&&!reader.IsDBNull(9) &&
                        reader.GetString(9).Length is >=1 and <=8192 && reader.GetString(9).IndexOf('\0')<0)
                        result=new(RuleOriginalUndoObservationDisposition.Held,epoch,head,count,undo,[],null,reader.GetString(9));
                    else if(state=="acknowledged" && !reader.IsDBNull(7)&&!reader.IsDBNull(8)&&reader.IsDBNull(9) &&
                        RuleOriginalUndoCodec.TryDecodeReceipt(undo,Array.AsReadOnly(reader.GetFieldValue<byte[]>(8)),reader.GetString(7),out var moves))
                        result=new(RuleOriginalUndoObservationDisposition.AcknowledgedLocal,epoch,head,count,undo,moves,reader.GetString(7),null);
                    else result=Bad();
                }
                if(await reader.ReadAsync(cancellationToken))result=Bad();
            }
        }
        catch(Exception error){first=error; ProfileMutationDomain.RecordCurrentBodyFailure(error);}
        finally
        {if(reader is not null)try{await RetireProfileSqlResourceAsync(reader);}catch(Exception error){first??=error;}
            if(command is not null)try{await RetireProfileSqlResourceAsync(command);}catch(Exception error){first??=error;}}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();return result!;
    }
}
